// Licensed to Finnovation Labs Limited under one or more agreements.
// Finnovation Labs Limited licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BankTests;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BrowserInteraction;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.ManualTestsSupport;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.AccountAndTransaction.Request;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.AccountAndTransaction.Response;
using FinnovationLabs.OpenBanking.Library.Connector.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FinnovationLabs.OpenBanking.Library.Connector.BankTests.Controllers.AccountAndTransaction;

[ApiController]
[ApiExplorerSettings(GroupName = "test")]
[Tags("Account Access Consent Auth Contexts")]
[Route(Path)]
public class TestingAccountAccessConsentAuthContextsController : ControllerBase
{
    private const string Path = "aisp/account-access-consent-auth-contexts";

    /// <summary>
    ///     Create account access consent auth context via Open Banking Connector and then perform test auth
    ///     (used by manual test)
    /// </summary>
    [HttpPost]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    public async Task<ActionResult<AccountAccessConsentAuthContextCreateResponse>> PostAsync(
        [FromBody]
        AccountAccessConsentAuthContext request)
    {
        // Check manual test is waiting for request
        AuthContextCreateHandler? handler = AuthContextCreateHandler.TryAcceptRequest();
        if (handler is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, AuthContextCreateHandler.NotWaitingMessage);
        }

        // Pass any failure to test
        try
        {
            // Create auth context via Open Banking Connector
            var apiClient = new AccountAndTransactionApiClient(new WebAppClient(handler.InnerClient));
            AccountAccessConsentAuthContextCreateResponse authContext =
                await apiClient.AccountAccessConsentAuthContextCreate(request);

            // Get consent (for bank registration)
            AccountAccessConsentCreateResponse consent = await apiClient.AccountAccessConsentRead(
                new ConsentReadParams
                {
                    Id = authContext.AccountAccessConsentId,
                    ModifiedBy = null,
                    ExtraHeaders = null,
                    PublicRequestUrlWithoutQuery = null,
                    ExcludeExternalApiOperation = true
                });

            // Set up test auth (test then performs it)
            await handler.SetUpTestAuth(
                consent.BankRegistrationId,
                authContext.AccountAccessConsentId,
                ConsentType.AccountAccessConsent,
                ConsentVariety.AccountAccessConsent,
                authContext.State,
                authContext.AuthUrl);

            return StatusCode(StatusCodes.Status201Created, authContext);
        }
        catch (Exception ex)
        {
            handler.SetFailed(ex);
            throw;
        }
    }
}
