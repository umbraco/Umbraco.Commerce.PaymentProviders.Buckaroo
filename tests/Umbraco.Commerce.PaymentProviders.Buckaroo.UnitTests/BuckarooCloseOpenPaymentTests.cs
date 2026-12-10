using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using BuckarooSdk.Connection;
using FluentAssertions;
using Moq;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.PaymentProviders;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo.UnitTests
{
    // Story PROV-BUCKAROO AC1-AC3 and R13. No spec here reaches Buckaroo: the cancel client talks to a fake HTTP
    // handler, and the transaction start is faked at the provider's seam.
    public class BuckarooCloseOpenPaymentTests
    {
        private const string Key = "7691587684B745B685D08DF0A2C4CB9E";
        private const string NewKey = "NEWKEY0000000000000000000000001";
        private const string WebsiteKey = "site-key";
        private const string SecretKey = "secret-key";

        private readonly Mock<ILogger<BuckarooOneTimePaymentProvider>> _logger = new();
        private readonly FakeHandler _handler = new();
        private readonly List<string> _events = [];

        // AC1
        [Fact]
        public void Given_A_Response_With_A_Key_When_The_Form_Is_Built_Then_The_Key_Is_Returned_As_Meta_Data()
        {
            PaymentFormResult result = BuckarooOneTimePaymentProvider.CreateFormResult(NewResponse(Key));

            result.MetaData.Should().Contain(BuckarooOneTimePaymentProvider.TransactionKeyMetaDataKey, Key);
        }

        [Fact]
        public void Given_A_Response_With_A_Key_When_The_Form_Is_Built_Then_The_Redirect_Url_Is_Kept()
        {
            PaymentFormResult result = BuckarooOneTimePaymentProvider.CreateFormResult(NewResponse(Key));

            result.Form.Action.Should().Be("https://pay.buckaroo.test/redirect");
        }

        [Fact]
        public void Given_A_Response_Without_A_Key_When_The_Form_Is_Built_Then_No_Key_Is_Stored()
        {
            PaymentFormResult result = BuckarooOneTimePaymentProvider.CreateFormResult(NewResponse(null));

            result.MetaData.Should().NotContainKey(BuckarooOneTimePaymentProvider.TransactionKeyMetaDataKey);
        }

        [Fact]
        public void Given_The_Provider_Then_The_Transaction_Key_Is_A_Declared_Meta_Data_Property()
        {
            NewProvider().TransactionMetaDataDefinitions.Should()
                .Contain(x => x.PropertyAlias == BuckarooOneTimePaymentProvider.TransactionKeyMetaDataKey);
        }

        // AC2: the cancel request, seen from the provider
        [Theory]
        [InlineData(true, "testcheckout.buckaroo.nl")]
        [InlineData(false, "checkout.buckaroo.nl")]
        public async Task Given_A_Stored_Key_When_Closing_Then_The_Cancel_Goes_To_The_Settings_Host_For_That_Key_With_The_Settings_Credentials(bool isTestMode, string expectedHost)
        {
            BuckarooOneTimeSettings settings = NewSettings(isTestMode);

            await NewProvider().CloseOpenPaymentAsync(NewContext(Key, settings));

            HttpRequestMessage request = _handler.Requests.Should().ContainSingle().Subject;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.Host.Should().Be(expectedHost);
            request.RequestUri.AbsolutePath.Should().Be("/json/Transaction/Cancel/" + Key);
            AssertSignedWith(request, SecretKey);
        }

        [Fact]
        public async Task Given_A_Stored_Key_When_Closing_Then_The_Callers_Token_Reaches_The_Request()
        {
            _handler.Respond = (_, token) =>
            {
                // Never answers: it only ends when the token is cancelled.
                var pending = new TaskCompletionSource<HttpResponseMessage>();
                token.Register(() => pending.TrySetCanceled(token));
                return pending.Task;
            };
            using var cts = new CancellationTokenSource();

            Task task = NewProvider().CloseOpenPaymentAsync(NewContext(Key, NewSettings(true)), cts.Token);
            await cts.CancelAsync();

            // WaitAsync only bounds a failing run: a client that ignored the token would time out here.
            Func<Task> act = () => task.WaitAsync(TimeSpan.FromSeconds(5));
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        // AC3
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        // Core trims property values, so a whitespace-only key arrives here as "".
        public async Task Given_No_Stored_Key_When_Closing_Then_Nothing_Is_Sent_And_Nothing_Is_Logged_At_Information_Or_Above(string? key)
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext(key, NewSettings(true)));

            _handler.Requests.Should().BeEmpty();
            VerifyNothingLoggedAtInformationOrAbove();
        }

        [Fact]
        public async Task Given_Buckaroo_Says_Not_Cancelled_When_Closing_Then_Information_Is_Logged_Without_The_Key_And_It_Does_Not_Throw()
        {
            _handler.Respond = (req, _) => Task.FromResult(NewSignedResponse(req, HttpStatusCode.OK, "{\"Key\":\"K\",\"IsCanceled\":false}", SecretKey));

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(Key, NewSettings(true)));

            await act.Should().NotThrowAsync();
            VerifyInfoLogged("not cancelled");
            VerifyNothingLoggedAtInformationWith(Key);
        }

        [Fact]
        public async Task Given_A_Cancelled_Transaction_When_Closing_Then_Nothing_Is_Logged_At_Information_Or_Above()
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext(Key, NewSettings(true)));

            VerifyNothingLoggedAtInformationOrAbove();
        }

        [Fact]
        public async Task Given_A_Stored_Key_When_Closing_Then_The_Key_Is_Only_Logged_At_Debug()
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext(Key, NewSettings(true)));

            _logger.Verify(x => x.Debug(It.IsAny<string>(), It.Is<object[]>(a => a.Contains(Key))), Times.Once);
            VerifyNothingLoggedAtInformationWith(Key);
        }

        [Fact]
        public async Task Given_A_Cancel_Failure_When_Closing_Then_It_Is_Thrown()
        {
            _handler.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(Key, NewSettings(true)));

            await act.Should().ThrowAsync<HttpRequestException>();
        }

        // R13: GenerateFormAsync closes the previous transaction first
        [Fact]
        public async Task Given_A_Previous_Key_When_The_Form_Is_Generated_Then_It_Is_Closed_Before_The_New_Key_Is_Stored()
        {
            var provider = NewProvider();
            _handler.Respond = (request, _) =>
            {
                _events.Add("cancel " + request.RequestUri!.Segments[^1]);
                return Task.FromResult(NewSignedResponse(request, HttpStatusCode.OK, "{\"Key\":\"K\",\"IsCanceled\":true}", SecretKey));
            };
            provider.StartTransactionAsync = _ =>
            {
                _events.Add("start");
                return Task.FromResult(NewResponse(NewKey));
            };

            PaymentFormResult result = await provider.GenerateFormAsync(NewContext(Key, NewSettings(true)));

            _events.Should().Equal("cancel " + Key, "start");
            result.MetaData.Should().Contain(BuckarooOneTimePaymentProvider.TransactionKeyMetaDataKey, NewKey);
        }

        [Fact]
        public async Task Given_No_Previous_Key_When_The_Form_Is_Generated_Then_Nothing_Is_Cancelled_And_The_Form_Is_Built()
        {
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(null, NewSettings(true)));

            _handler.Requests.Should().BeEmpty();
            result.MetaData.Should().Contain(BuckarooOneTimePaymentProvider.TransactionKeyMetaDataKey, NewKey);
            VerifyNothingLoggedAtInformationOrAbove();
        }

        [Fact]
        public async Task Given_The_Close_Fails_When_The_Form_Is_Generated_Then_A_Warning_Without_The_Key_Or_Exception_Is_Logged_And_The_Form_Is_Still_Built()
        {
            _handler.Respond = (_, _) => throw new HttpRequestException($"Buckaroo refused transaction {Key}");

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(Key, NewSettings(true)));

            result.MetaData.Should().Contain(BuckarooOneTimePaymentProvider.TransactionKeyMetaDataKey, NewKey);
            var warnings = _logger.Invocations.Where(i => i.Method.Name == "Warn").ToList();
            warnings.Should().ContainSingle();
            warnings.Single().Arguments.SelectMany(Flatten).Should().Contain("ORDER-1");
            // No entry above Debug may carry an exception, or the key in any argument or in its text.
            foreach (var entry in _logger.Invocations.Where(i => i.Method.Name != "Debug" && i.Method.Name != "IsEnabled"))
            {
                entry.Arguments.SelectMany(Flatten).Any(a => a is Exception || (a != null && a.ToString()!.Contains(Key, StringComparison.Ordinal))).Should().BeFalse();
            }

            // The detail is kept at Debug, with the key.
            _logger.Invocations.Any(i => i.Method.Name == "Debug" && i.Arguments[0] is string template && template.Contains("could not be closed", StringComparison.Ordinal) && i.Arguments.SelectMany(Flatten).Any(a => a is string text && text == Key)).Should().BeTrue();
        }

        private static IEnumerable<object?> Flatten(object? argument) => argument is object[] items ? items : [argument];

        [Fact]
        public async Task Given_The_Caller_Cancels_During_The_Close_When_The_Form_Is_Generated_Then_The_Cancellation_Propagates_And_No_Transaction_Is_Started()
        {
            using var cts = new CancellationTokenSource();
            _handler.Respond = async (_, token) =>
            {
                await cts.CancelAsync();
                token.ThrowIfCancellationRequested();
                return default!;
            };
            var provider = NewProvider();
            provider.StartTransactionAsync = _ =>
            {
                _events.Add("start");
                return Task.FromResult(NewResponse(NewKey));
            };

            Func<Task> act = () => provider.GenerateFormAsync(NewContext(Key, NewSettings(true)), cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            _events.Should().BeEmpty();
        }

        // The cancel client
        [Fact]
        public async Task Given_Credentials_When_The_Cancel_Client_Runs_Then_The_Request_Carries_A_Valid_Hmac_Authorization()
        {
            await NewClient().CancelAsync(NewSettings(true), Key, CancellationToken.None);

            HttpRequestMessage request = _handler.Requests.Should().ContainSingle().Subject;
            request.Headers.Authorization!.Scheme.Should().Be("hmac");
            request.Headers.Authorization.Parameter.Should().StartWith(WebsiteKey + ":");
            AssertSignedWith(request, SecretKey);
            AssertNotSignedWith(request, "another-secret");
        }

        [Fact]
        public async Task Given_A_Key_With_Reserved_Characters_When_The_Cancel_Client_Runs_Then_It_Is_Escaped_As_One_Path_Segment()
        {
            await NewClient().CancelAsync(NewSettings(true), "a/b?c#d", CancellationToken.None);

            _handler.Requests.Should().ContainSingle().Which.RequestUri!.OriginalString
                .Should().Be("https://testcheckout.buckaroo.nl/json/Transaction/Cancel/a%2Fb%3Fc%23d");
        }

        [Theory]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData(".")]
        [InlineData("..")]
        public async Task Given_An_Invalid_Key_When_The_Cancel_Client_Runs_Then_It_Is_Rejected_Without_Sending(string key)
        {
            Func<Task> act = () => NewClient().CancelAsync(NewSettings(true), key, CancellationToken.None);

            await act.Should().ThrowAsync<ArgumentException>();
            _handler.Requests.Should().BeEmpty();
        }

        [Fact]
        public async Task Given_Blank_Credentials_When_The_Cancel_Client_Runs_Then_It_Is_Rejected_Without_Sending()
        {
            Func<Task> act = () => NewClient().CancelAsync(new BuckarooOneTimeSettings(), Key, CancellationToken.None);

            await act.Should().ThrowAsync<BuckarooInvalidSettingsException>();
            _handler.Requests.Should().BeEmpty();
        }

        [Theory]
        [InlineData("{\"Key\":\"K\",\"IsCanceled\":true}", true)]
        [InlineData("{\"Key\":\"K\",\"IsCanceled\":false}", false)]
        public async Task Given_A_Cancel_Response_When_The_Cancel_Client_Runs_Then_The_Result_Matches_IsCanceled(string json, bool expected)
        {
            _handler.Respond = (req, _) => Task.FromResult(NewSignedResponse(req, HttpStatusCode.OK, json, SecretKey));

            bool cancelled = await NewClient().CancelAsync(NewSettings(true), Key, CancellationToken.None);

            cancelled.Should().Be(expected);
        }

        [Theory]
        [InlineData("{\"Key\":\"K\"}")]
        [InlineData("{\"IsCanceled\":\"yes\"}")]
        [InlineData("[]")]
        public async Task Given_A_Response_That_Does_Not_Say_Cancelled_When_The_Cancel_Client_Runs_Then_It_Throws(string json)
        {
            _handler.Respond = (req, _) => Task.FromResult(NewSignedResponse(req, HttpStatusCode.OK, json, SecretKey));

            Func<Task> act = () => NewClient().CancelAsync(NewSettings(true), Key, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        [Theory]
        [InlineData(HttpStatusCode.Forbidden)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.InternalServerError)]
        public async Task Given_An_Error_Status_When_The_Cancel_Client_Runs_Then_It_Throws(HttpStatusCode status)
        {
            _handler.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(status));

            Func<Task> act = () => NewClient().CancelAsync(NewSettings(true), Key, CancellationToken.None);

            await act.Should().ThrowAsync<HttpRequestException>();
        }

        [Fact]
        public async Task Given_A_Response_Signed_With_Another_Secret_When_The_Cancel_Client_Runs_Then_It_Throws()
        {
            _handler.Respond = (req, _) => Task.FromResult(NewSignedResponse(req, HttpStatusCode.OK, "{\"IsCanceled\":true}", "another-secret"));

            Func<Task> act = () => NewClient().CancelAsync(NewSettings(true), Key, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not-a-signature")]
        public async Task Given_A_Response_Without_A_Usable_Signature_When_The_Cancel_Client_Runs_Then_It_Throws(string? header)
        {
            _handler.Respond = (_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"IsCanceled\":true}") };
                if (header is not null)
                {
                    response.Headers.TryAddWithoutValidation("Authorization", header);
                }

                return Task.FromResult(response);
            };

            Func<Task> act = () => NewClient().CancelAsync(NewSettings(true), Key, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        [Fact]
        public async Task Given_No_Fake_Handler_When_The_Default_Cancel_Client_Runs_Then_The_Guard_Blocks_The_Request()
        {
            Func<Task> act = () => new BuckarooCancelClient().CancelAsync(NewSettings(true), Key, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("A spec tried to call*");
        }

        private static BuckarooOneTimeSettings NewSettings(bool isTestMode) =>
            new() { WebsiteKey = WebsiteKey, ApiKey = SecretKey, IsTestMode = isTestMode };

        private BuckarooCancelClient NewClient() => new(new HttpClient(_handler));

        private BuckarooOneTimePaymentProvider NewProvider() =>
            new(null!, _logger.Object, null!)
            {
                CancelClient = NewClient(),
                StartTransactionAsync = _ => Task.FromResult(NewResponse(NewKey)),
            };

        private void VerifyInfoLogged(string fragment) =>
            _logger.Verify(
                x => x.Info(It.Is<string>(m => m.Contains(fragment, StringComparison.Ordinal)), It.IsAny<object[]>()),
                Times.Once);

        // Commerce's logger has many Information-or-above overloads, so this checks every recorded call:
        // only Debug, Verbose and IsEnabled are allowed.
        private void VerifyNothingLoggedAtInformationOrAbove() =>
            _logger.Invocations.Select(i => i.Method.Name).Should().OnlyContain(n => n == "Debug" || n == "Verbose" || n == "IsEnabled");

        private void VerifyNothingLoggedAtInformationWith(string value) =>
            _logger.Verify(x => x.Info(It.IsAny<string>(), It.Is<object[]>(a => a.Contains(value))), Times.Never);

        private static string EncodedUri(HttpRequestMessage request) =>
            WebUtility.UrlEncode(request.RequestUri!.Authority + request.RequestUri.PathAndQuery).ToLowerInvariant();

        private static bool IsSignedWith(HttpRequestMessage request, string secret) =>
            new SignatureCalculationService().VerifySignature([], "GET", EncodedUri(request), secret, "hmac " + request.Headers.Authorization!.Parameter);

        private static void AssertSignedWith(HttpRequestMessage request, string secret) =>
            IsSignedWith(request, secret).Should().BeTrue("the request must be signed with the settings' secret key");

        private static void AssertNotSignedWith(HttpRequestMessage request, string secret) =>
            IsSignedWith(request, secret).Should().BeFalse();

        // An answer Buckaroo would sign: the same scheme, over the response body.
        private static HttpResponseMessage NewSignedResponse(HttpRequestMessage request, HttpStatusCode status, string json, string secret)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("Authorization", "hmac " + new SignatureCalculationService().CalculateSignature(
                Encoding.UTF8.GetBytes(json), "GET", "1700000000", "nonce", EncodedUri(request), WebsiteKey, secret));
            return response;
        }

        private static BuckarooSdk.DataTypes.Response.RequestResponse NewResponse(string? key) => new()
        {
            Key = key!,
            RequiredAction = new BuckarooSdk.DataTypes.Response.RequiredAction { RedirectURL = "https://pay.buckaroo.test/redirect" },
        };

        private sealed class FakeHandler : HttpMessageHandler
        {
            public List<HttpRequestMessage> Requests { get; } = [];

            public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Respond { get; set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return Respond is null
                    ? NewSignedResponse(request, HttpStatusCode.OK, "{\"Key\":\"K\",\"IsCanceled\":true}", SecretKey)
                    : await Respond(request, cancellationToken).ConfigureAwait(false);
            }
        }

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static T Create<T>(params object?[] args) => (T)Activator.CreateInstance(typeof(T), Flags, null, args, null)!;

        private static void Set(object target, string property, object? value)
            => target.GetType().GetProperty(property, Flags)!.SetValue(target, value);

        // Core's order and context types have internal constructors, so build them by reflection.
        private static PaymentProviderContext<BuckarooOneTimeSettings> NewContext(string? transactionKey, BuckarooOneTimeSettings settings)
        {
            var state = Create<OrderState>(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true);
            Set(state, nameof(OrderState.OrderNumber), "ORDER-1");
            Set(state, nameof(OrderState.ShippingMethodId), Guid.NewGuid());
            Set(state, nameof(OrderState.TransactionAmount), ReadOnlyOrderTransactionAmount.ZeroValue(state.CurrencyId));
            if (transactionKey is not null)
            {
                state.Properties.Add(BuckarooOneTimePaymentProvider.TransactionKeyMetaDataKey, new PropertyValue(transactionKey, true));
            }

            var order = Create<OrderReadOnly>(state);
            var urls = Create<PaymentProviderUrlsContext>(string.Empty, string.Empty, string.Empty, string.Empty);
            var baseCtx = Create<PaymentProviderContext>(order, new Dictionary<string, string>(), urls);

            return Create<PaymentProviderContext<BuckarooOneTimeSettings>>(baseCtx, settings);
        }
    }
}
