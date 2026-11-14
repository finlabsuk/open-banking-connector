// Licensed to Finnovation Labs Limited under one or more agreements.
// Finnovation Labs Limited licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BankTests;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.BrowserInteraction;
using FinnovationLabs.OpenBanking.Library.Connector.BankTests.ManualTestsSupport;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.VariableRecurringPayments.Request;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.VariableRecurringPayments.Response;
using FinnovationLabs.OpenBanking.Library.Connector.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FinnovationLabs.OpenBanking.Library.Connector.BankTests.Controllers.VariableRecurringPayments;

[ApiController]
[ApiExplorerSettings(GroupName = "test")]
[Tags("Domestic VRP Consent Auth Contexts")]
[Route(Path)]
public class TestingDomesticVrpConsentAuthContextsController : ControllerBase
{
    private const string Path = "vrp/domestic-vrp-consent-auth-contexts";

    /// <summary>
    ///     Create domestic VRP consent auth context via Open Banking Connector and then perform test auth
    ///     (used by manual test)
    /// </summary>
    [HttpPost]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    public async Task<ActionResult<DomesticVrpConsentAuthContextCreateResponse>> PostAsync(
        [FromBody]
        DomesticVrpConsentAuthContext request)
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
            var apiClient = new VariableRecurringPaymentsApiClient(new WebAppClient(handler.InnerClient));
            DomesticVrpConsentAuthContextCreateResponse authContext =
                await apiClient.DomesticVrpConsentAuthContextCreate(request);

            // Get consent (for bank registration)
            DomesticVrpConsentCreateResponse consent = await apiClient.DomesticVrpConsentRead(
                new ConsentReadParams
                {
                    Id = authContext.DomesticVrpConsentId,
                    ModifiedBy = null,
                    ExtraHeaders = null,
                    PublicRequestUrlWithoutQuery = null,
                    ExcludeExternalApiOperation = true
                });

            // Set up test auth (test then performs it)
            await handler.SetUpTestAuth(
                consent.BankRegistrationId,
                authContext.DomesticVrpConsentId,
                ConsentType.DomesticVrpConsent,
                ConsentVariety.DomesticVrpConsent,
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
