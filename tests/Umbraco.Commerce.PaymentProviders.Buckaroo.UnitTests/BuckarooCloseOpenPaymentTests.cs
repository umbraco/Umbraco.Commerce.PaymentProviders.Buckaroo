using System.Reflection;
using FluentAssertions;
using Moq;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.PaymentProviders;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo.UnitTests
{
    // Story PROV-BUCKAROO AC1-AC3. No spec here sends a request: the cancel call is faked at the provider's
    // seam, and the SDK request is only built and inspected, never executed.
    public class BuckarooCloseOpenPaymentTests
    {
        private const string Key = "7691587684B745B685D08DF0A2C4CB9E";

        private readonly Mock<ILogger<BuckarooOneTimePaymentProvider>> _logger = new();
        private readonly FakeCancelClient _client = new();
        private int _sends;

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

        // AC2
        [Fact]
        public async Task Given_A_Stored_Key_When_Closing_Then_The_Cancel_Is_Sent_For_That_Key_With_The_Settings_And_Token()
        {
            var settings = new BuckarooOneTimeSettings { WebsiteKey = "site", ApiKey = "secret" };
            using var cts = new CancellationTokenSource();

            await NewProvider().CloseOpenPaymentAsync(NewContext(Key, settings), cts.Token);

            _client.Calls.Should().ContainSingle().Which.Should().Be((settings, Key, cts.Token));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void Given_Settings_When_The_Cancel_Request_Is_Built_Then_Credentials_And_Host_Come_From_The_Settings(bool isTestMode, bool expectedIsLive)
        {
            var settings = new BuckarooOneTimeSettings { WebsiteKey = "site-key", ApiKey = "secret-key", IsTestMode = isTestMode };

            object request = SdkRequest(BuckarooCancelClient.PrepareRequest(settings, Key));

            Read<string>(request, "WebsiteKey").Should().Be("site-key");
            Read<string>(request, "ApiKey").Should().Be("secret-key");
            Read<bool>(request, "IsLive").Should().Be(expectedIsLive);
            Read<string>(request, "Endpoint").Should().EndWith("/json/transaction/cancelmultiple");
        }

        [Fact]
        public void Given_A_Key_When_The_Cancel_Request_Is_Built_Then_It_Is_The_Only_Transaction_Cancelled()
        {
            var settings = new BuckarooOneTimeSettings { WebsiteKey = "site", ApiKey = "secret" };

            var configured = BuckarooCancelClient.PrepareRequest(settings, Key);

            object cancel = Read<object>(configured, "CancelTransaction");
            Read<BuckarooSdk.DataTypes.RequestBases.CancelTransactionBase>(cancel, "CancelTransactionBase")
                .Transactions.Should().ContainSingle().Which.Key.Should().Be(Key);
        }

        [Fact]
        public async Task Given_A_Cancelled_Token_When_The_Cancel_Client_Runs_Then_It_Stops_Before_Building_Or_Sending()
        {
            // Blank credentials would fail the request build, so only the explicit token check can win.
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            Func<Task> act = () => NewCancelClient().CancelAsync(new BuckarooOneTimeSettings(), Key, cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            _sends.Should().Be(0);
        }

        [Fact]
        public async Task Given_A_Token_Cancelled_While_The_Sdk_Call_Is_Running_When_The_Cancel_Client_Runs_Then_The_Caller_Stops_Waiting()
        {
            var settings = new BuckarooOneTimeSettings { WebsiteKey = "site", ApiKey = "secret" };
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var cts = new CancellationTokenSource();
            var client = new BuckarooCancelClient(_ =>
            {
                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return null;
            });

            Task task = client.CancelAsync(settings, Key, cts.Token);
            started.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            await cts.CancelAsync();

            // WaitAsync only bounds a failing run: a client that kept waiting would time out here instead of hanging.
            Func<Task> act = () => task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await act.Should().ThrowAsync<OperationCanceledException>("the caller must stop waiting when the token is cancelled");
            }
            finally
            {
                release.Set();
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData(".")]
        [InlineData("..")]
        public async Task Given_An_Invalid_Key_When_The_Cancel_Client_Runs_Then_It_Is_Rejected_Without_Sending(string key)
        {
            var settings = new BuckarooOneTimeSettings { WebsiteKey = "site", ApiKey = "secret" };

            Func<Task> act = () => NewCancelClient().CancelAsync(settings, key, CancellationToken.None);

            await act.Should().ThrowAsync<ArgumentException>();
            _sends.Should().Be(0);
        }

        // AC3
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task Given_No_Stored_Key_When_Closing_Then_Nothing_Is_Sent_And_Information_Is_Logged(string? key)
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext(key, new BuckarooOneTimeSettings()));

            _client.Calls.Should().BeEmpty();
            VerifyInfoLogged("nothing to close");
        }

        [Fact]
        public async Task Given_Buckaroo_Says_Not_Cancellable_When_Closing_Then_Information_Is_Logged_And_It_Does_Not_Throw()
        {
            _client.Result = new BuckarooCancelResult(BuckarooCancelOutcome.NotCancellable, "490 Failed");

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(Key, new BuckarooOneTimeSettings()));

            await act.Should().NotThrowAsync();
            VerifyInfoLogged("not cancellable");
            _logger.Verify(x => x.Info(It.IsAny<string>(), It.Is<object[]>(a => a.Contains("490 Failed"))), Times.Once);
        }

        [Fact]
        public void Given_A_Response_With_A_Status_When_It_Is_Read_Then_The_Status_Detail_Is_Returned()
        {
            BuckarooCancelClient.ParseOutcome("{\"Key\":\"K\",\"IsCanceled\":false,\"Status\":{\"Code\":{\"Code\":690,\"Description\":\"Rejected\"}}}", "K")
                .StatusDetail.Should().Be("690 Rejected");
        }

        [Fact]
        public async Task Given_A_Cancel_Failure_When_Closing_Then_It_Is_Thrown()
        {
            _client.Failure = new InvalidOperationException("boom");

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(Key, new BuckarooOneTimeSettings()));

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        }

        [Theory]
        [InlineData("{\"Key\":\"K\",\"IsCanceled\":true}", true)]
        [InlineData("{\"Key\":\"K\",\"IsCanceled\":false}", false)]
        [InlineData("{\"Transactions\":[{\"Key\":\"OTHER\",\"IsCanceled\":true},{\"Key\":\"k\",\"IsCanceled\":false}]}", false)]
        [InlineData("{\"Transactions\":[{\"Key\":\"K\",\"IsCanceled\":true}]}", true)]
        public void Given_A_Cancel_Response_When_It_Is_Read_Then_The_Outcome_Matches(string json, bool expectedCancelled)
        {
            BuckarooCancelClient.ParseOutcome(json, "K").Outcome.Should().Be(expectedCancelled ? BuckarooCancelOutcome.Cancelled : BuckarooCancelOutcome.NotCancellable);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("{\"Status\":{\"Code\":{\"Code\":490}}}")]
        [InlineData("{\"Transactions\":[{\"Key\":\"OTHER\",\"IsCanceled\":true}]}")]
        [InlineData("[]")]
        public void Given_A_Response_That_Does_Not_Say_Cancelled_When_It_Is_Read_Then_It_Throws(string? json)
        {
            Action act = () => BuckarooCancelClient.ParseOutcome(json, "K");

            act.Should().Throw<InvalidOperationException>();
        }

        // A cancel client whose SDK step records the send and returns nothing, so it can never reach a host.
        private BuckarooCancelClient NewCancelClient() => new(_ =>
        {
            _sends++;
            return null;
        });

        private void VerifyInfoLogged(string fragment) =>
            _logger.Verify(
                x => x.Info(It.Is<string>(m => m.Contains(fragment, StringComparison.Ordinal)), It.IsAny<object[]>()),
                Times.Once);

        private BuckarooOneTimePaymentProvider NewProvider() =>
            new(null!, _logger.Object, null!) { CancelClient = _client };

        private static BuckarooSdk.DataTypes.Response.RequestResponse NewResponse(string? key) => new()
        {
            Key = key!,
            RequiredAction = new BuckarooSdk.DataTypes.Response.RequiredAction { RedirectURL = "https://pay.buckaroo.test/redirect" },
        };

        private sealed class FakeCancelClient : IBuckarooCancelClient
        {
            public List<(BuckarooSettingsBase Settings, string Key, CancellationToken Token)> Calls { get; } = [];

            public BuckarooCancelResult Result { get; set; } = new(BuckarooCancelOutcome.Cancelled);

            public Exception? Failure { get; set; }

            public Task<BuckarooCancelResult> CancelAsync(BuckarooSettingsBase settings, string transactionKey, CancellationToken cancellationToken)
            {
                Calls.Add((settings, transactionKey, cancellationToken));
                return Failure is null ? Task.FromResult(Result) : Task.FromException<BuckarooCancelResult>(Failure);
            }
        }

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static T Read<T>(object target, string property) => (T)target.GetType().GetProperty(property, Flags)!.GetValue(target)!;

        // ConfiguredCancelTransaction -> CancelTransaction -> AuthenticatedRequest -> Request (SDK internals)
        private static object SdkRequest(object configured) =>
            Read<object>(Read<object>(Read<object>(configured, "CancelTransaction"), "Request"), "Request");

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
