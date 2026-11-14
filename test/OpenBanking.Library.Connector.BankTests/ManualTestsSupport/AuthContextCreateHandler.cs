// Licensed to Finnovation Labs Limited under one or more agreements.
// Finnovation Labs Limited licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.Json;
using FinnovationLabs.OpenBanking.Library.Connector.BankProfiles;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BankTests;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BrowserInteraction;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.Models.Repository;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Fapi;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.Management.Response;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.Response;
using FinnovationLabs.OpenBanking.Library.Connector.Operations;
using FinnovationLabs.OpenBanking.Library.Connector.Utility;

namespace FinnovationLabs.OpenBanking.Library.Connector.BankTests.ManualTestsSupport;

/// <summary>
///     Everything needed to perform test auth for a created auth context.
/// </summary>
internal record PendingAuth(
    RedirectObserver RedirectObserver,
    string AuthUrl,
    BankProfile BankProfile,
    OAuth2ResponseMode DefaultResponseMode,
    BankUser? BankUser,
    ConsentVariety ConsentVariety);

/// <summary>
///     Accepts a single auth context create request for the waiting test, sets up test auth and passes it to
///     the test.
/// </summary>
internal class AuthContextCreateHandler(HttpClient innerClient, IBankProfileService bankProfileService)
{
    public const string NotWaitingMessage = "No manual test is waiting for an auth context create request.";
    private readonly AuthContextsApiClient _authContextsApiClient = new(new WebAppClient(innerClient));
    private readonly ManagementApiClient _managementApiClient = new(new WebAppClient(innerClient));

    private readonly TaskCompletionSource<PendingAuth> _pendingAuthTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _requestAccepted;

    // Client for Open Banking Connector under test
    public HttpClient InnerClient => innerClient;

    // Accepts request and returns handler if a test is waiting for one, otherwise returns null
    public static AuthContextCreateHandler? TryAcceptRequest()
    {
        AuthContextCreateHandler? handler = TestingMethods.Instance.AuthContextCreateHandler;
        return handler is not null && Interlocked.CompareExchange(ref handler._requestAccepted, 1, 0) == 0
            ? handler
            : null;
    }

    public void SetFailed(Exception ex) => _pendingAuthTcs.TrySetException(ex);

    public async Task<PendingAuth> WaitForAuthContextCreate(TimeSpan timeout)
    {
        try
        {
            return await _pendingAuthTcs.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"No auth context create request received within {timeout.TotalMinutes} minutes.");
        }
    }

    // Sets up test auth and passes it to test
    public async Task SetUpTestAuth(
        Guid bankRegistrationId,
        Guid consentId,
        ConsentType consentType,
        ConsentVariety consentVariety,
        string state,
        string authUrl)
    {
        // Get bank registration
        BankRegistrationResponse bankRegistration = await _managementApiClient.BankRegistrationRead(
            new BankRegistrationReadParams
            {
                Id = bankRegistrationId,
                ModifiedBy = null,
                ExcludeExternalApiOperation = true
            });

        // Get bank profile and default response mode (as in bank tests)
        BankProfile bankProfile = bankProfileService.GetBankProfile(bankRegistration.BankProfile);
        OAuth2ResponseMode defaultResponseMode =
            bankRegistration.DefaultResponseModeOverride ?? bankProfile.DefaultResponseMode;

        // Get bank user (only needed for automated auth)
        BankUser? bankUser = bankProfile.SupportsSca
            ? null
            : await GetBankUser(bankRegistration);

        // Create redirect observer (PerformAuth uses it to catch redirect)
        var redirectObserver = new RedirectObserver
        {
            ConsentId = consentId,
            ConsentType = consentType,
            ProcessRedirectFcn = ProcessRedirectFcn
        };
        redirectObserver.AssociatedStates.Add(state);

        _pendingAuthTcs.TrySetResult(
            new PendingAuth(redirectObserver, authUrl, bankProfile, defaultResponseMode, bankUser, consentVariety));
    }

    private static async Task<BankUser> GetBankUser(BankRegistrationResponse bankRegistration)
    {
        // Read bank registrations list (as in bank tests)
        string bankRegistrationEnvFile = Path.Combine(
            AppConfiguration.RequestsDirectory,
            "BankRegistration",
            "http-client.private.env.json");
        var bankRegistrationEnvs = await DataFile.ReadFile<BankRegistrationEnvFile>(
            bankRegistrationEnvFile,
            new JsonSerializerOptions());

        // Find entry for bank registration
        BankRegistrationEnv bankRegistrationEnv =
            bankRegistrationEnvs.Values
                .FirstOrDefault(x => x.ExternalApiBankRegistrationId == bankRegistration.ExternalApiId) ??
            throw new InvalidOperationException(
                $"No entry found in {bankRegistrationEnvFile} for bank registration with " +
                $"ExternalApiId {bankRegistration.ExternalApiId} (needed for automated auth).");

        // Get bank user (as in bank tests)
        if (bankRegistrationEnv.SandboxAuthUserName is null)
        {
            throw new InvalidOperationException(
                $"No SandboxAuthUserName in {bankRegistrationEnvFile} for bank registration with " +
                $"ExternalApiId {bankRegistration.ExternalApiId} (needed for automated auth).");
        }
        return new BankUser
        {
            UserNameOrNumber = bankRegistrationEnv.SandboxAuthUserName,
            Password = bankRegistrationEnv.SandboxAuthPassword ?? string.Empty,
            ExtraWord1 = bankRegistrationEnv.SandboxAuthExtraWord1 ?? string.Empty,
            ExtraWord2 = bankRegistrationEnv.SandboxAuthExtraWord2 ?? string.Empty,
            ExtraWord3 = bankRegistrationEnv.SandboxAuthExtraWord3 ?? string.Empty
        };
    }

    private Task<AuthContextUpdateAuthResultResponse> ProcessRedirectFcn(TestingAuthResult result) =>
        _authContextsApiClient.RedirectDelegate(result.RedirectParameters);
}
