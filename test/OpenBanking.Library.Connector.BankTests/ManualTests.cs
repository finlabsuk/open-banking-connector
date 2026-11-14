// Licensed to Finnovation Labs Limited under one or more agreements.
// Finnovation Labs Limited licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using FinnovationLabs.OpenBanking.Library.Connector.BankProfiles;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BankTests;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BrowserInteraction;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.Configuration;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.ManualTestsSupport;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.Response;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FinnovationLabs.OpenBanking.Library.Connector.BankTests;

/// <summary>
///     Tests needing a person. To run one, comment out its [Ignore] locally (don't commit) and run it alone.
///     Enable only one at a time. Bank tests (AppTests) fail while one is enabled (they'd reset the encryption key).
/// </summary>
[TestClass]
[DoNotParallelize]
public class ManualTests
{
    private static readonly TimeSpan AuthContextCreateTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     Names of enabled manual tests (test methods without [Ignore]).
    /// </summary>
    internal static IReadOnlyList<string> EnabledTests { get; } =
    [
        .. typeof(ManualTests).GetMethods()
            .Where(
                x => x.IsDefined(typeof(TestMethodAttribute), false) &&
                     !x.IsDefined(typeof(IgnoreAttribute), false))
            .Select(x => x.Name)
    ];

    /// <summary>
    ///     Waits for an auth context create request to the testing host (same API as Open Banking Connector),
    ///     creates the auth context and then does test auth (email for SCA banks, automated browser otherwise).
    /// </summary>
    [TestMethod]
    [TestCategory("Manual")]
    [Ignore("Manual test: comment out [Ignore] locally to run. Do not commit commented out.")]
    public async Task AllowTestAuthViaAuthContextCreate()
    {
        // Get services
        IServiceProvider testServiceProvider = AssemblyFixtures.AppContextFixture.Host.Services;
        IServiceProvider appServiceProvider = AssemblyFixtures.BankTestingFixture.Services;
        BankTestSettings bankTestSettings =
            testServiceProvider.GetRequiredService<IOptions<BankTestSettings>>().Value;
        var bankProfileService = appServiceProvider.GetRequiredService<IBankProfileService>();

        // Set up test auth (browser and email settings)
        var consentAuth = ConsentAuth.Create(bankTestSettings, bankProfileService);

        // Register handler for auth context create requests
        using HttpClient httpClient = AssemblyFixtures.BankTestingFixture.CreateClient();
        var handler = new AuthContextCreateHandler(httpClient, bankProfileService);
        TestingMethods.Instance.AuthContextCreateHandler = handler;

        try
        {
            // Wait for auth context create request
            Console.WriteLine(
                $"ManualTests: waiting up to {AuthContextCreateTimeout.TotalMinutes} minutes for auth context create request.");
            PendingAuth pendingAuth = await handler.WaitForAuthContextCreate(AuthContextCreateTimeout);
            Console.WriteLine(
                $"ManualTests: auth context created for {pendingAuth.RedirectObserver.ConsentType} " +
                $"(ID = {pendingAuth.RedirectObserver.ConsentId}). Starting auth.");

            // Perform auth
            AuthContextUpdateAuthResultResponse authResultResponse = await consentAuth.PerformAuth(
                pendingAuth.RedirectObserver,
                pendingAuth.AuthUrl,
                pendingAuth.BankProfile.SupportsSca,
                pendingAuth.DefaultResponseMode,
                pendingAuth.BankUser,
                pendingAuth.BankProfile.BankProfileEnum,
                pendingAuth.ConsentVariety);
            Console.WriteLine(
                $"ManualTests: redirect processed for {authResultResponse.ConsentType} " +
                $"(ID = {authResultResponse.ConsentId}).");
        }
        finally
        {
            TestingMethods.Instance.AuthContextCreateHandler = null;
        }
    }
}
