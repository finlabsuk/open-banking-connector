// Licensed to Finnovation Labs Limited under one or more agreements.
// Finnovation Labs Limited licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FinnovationLabs.OpenBanking.Library.BankApiModels.Json;
using FinnovationLabs.OpenBanking.Library.Connector.BankProfiles;
using FinnovationLabs.OpenBanking.Library.Connector.BankProfiles.CustomBehaviour;
using FinnovationLabs.OpenBanking.Library.Connector.Fluent;
using FinnovationLabs.OpenBanking.Library.Connector.Http;
using FinnovationLabs.OpenBanking.Library.Connector.Instrumentation;
using FinnovationLabs.OpenBanking.Library.Connector.Metrics;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Cache.Management;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Fapi;
using FinnovationLabs.OpenBanking.Library.Connector.Models.Public.Management;
using FinnovationLabs.OpenBanking.Library.Connector.Security;
using FinnovationLabs.OpenBanking.Library.Connector.Services;
using Jose;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json;
using JsonWebKey = FinnovationLabs.OpenBanking.Library.Connector.Models.Fapi.JsonWebKey;

namespace FinnovationLabs.OpenBanking.Library.Connector.Operations.ExternalApi;

internal class GrantPost : IGrantPost
{
    // Non-MTLS client for accessing JwksUri
    private readonly IApiClient _apiClient;

    private readonly IInstrumentationClient _instrumentationClient;
    private readonly IMemoryCache _memoryCache;
    private readonly ITimeProvider _timeProvider;

    public GrantPost(
        IApiClient apiClient,
        IInstrumentationClient instrumentationClient,
        IMemoryCache memoryCache,
        ITimeProvider timeProvider)
    {
        _apiClient = apiClient;
        _instrumentationClient = instrumentationClient;
        _memoryCache = memoryCache;
        _timeProvider = timeProvider;
    }

    public async Task<(string? ExternalApiUserId, Acr? Acr, DateTimeOffset? AuthTime)> ValidateIdTokenAuthEndpoint(
        string idTokenEncoded,
        string code,
        string state,
        IdTokenProcessingCustomBehaviour? idTokenProcessingCustomBehaviour,
        IdTokenProcessingCustomBehaviour? baseIdTokenProcessingCustomBehaviour,
        string jwksUri,
        JwksGetCustomBehaviour? jwksGetCustomBehaviour,
        string bankIssuerUrl,
        string externalApiClientId,
        string externalApiConsentId,
        string expectedNonce,
        bool supportsSca,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        string? externalApiUserId)
    {
        // Check for empty token
        if (string.IsNullOrEmpty(idTokenEncoded))
        {
            throw new InvalidOperationException("Parameter id_token is empty string.");
        }

        // Decode and deserialise ID token
        var idTokenObject = await DeserialiseIdToken<IdTokenAuthEndpoint>(
            idTokenEncoded,
            idTokenProcessingCustomBehaviour,
            baseIdTokenProcessingCustomBehaviour,
            jwksUri,
            bankProfileForTppReportingMetrics,
            jwksGetCustomBehaviour);

        ValidateIdTokenCommon(
            idTokenObject,
            bankIssuerUrl,
            externalApiClientId,
            externalApiConsentId,
            expectedNonce,
            supportsSca,
            idTokenProcessingCustomBehaviour,
            baseIdTokenProcessingCustomBehaviour,
            IdTokenSource.AuthRedirect);

        // Validate ID token subject claim
        if (string.IsNullOrEmpty(idTokenObject.Subject))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(
                    idTokenObject,
                    IdTokenSource.AuthRedirect,
                    IdTokenValidationErrorType.SubjectEmpty));
        }
        IdTokenSubClaimType idTokenSubClaimType =
            IdTokenProcessingCustomBehaviour.GetIdTokenSubClaimType(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        string? outputExternalApiUserId = externalApiUserId; // unchanged by default
        switch (idTokenSubClaimType)
        {
            case IdTokenSubClaimType.EndUserId:
                if (externalApiUserId is null)
                {
                    outputExternalApiUserId = idTokenObject.Subject;
                }
                else
                {
                    if (!string.Equals(idTokenObject.Subject, externalApiUserId))
                    {
                        throw new HttpResponseException(
                            new IdTokenValidationError(
                                idTokenObject,
                                IdTokenSource.AuthRedirect,
                                IdTokenValidationErrorType.SubjectEndUserIdMismatch));
                    }
                }

                break;
            case IdTokenSubClaimType.ConsentId:
                if (!string.Equals(idTokenObject.Subject, externalApiConsentId))
                {
                    throw new HttpResponseException(
                        new IdTokenValidationError(
                            idTokenObject,
                            IdTokenSource.AuthRedirect,
                            IdTokenValidationErrorType.SubjectConsentIdMismatch));
                }

                break;
            case IdTokenSubClaimType.ClientId:
                if (!string.Equals(idTokenObject.Subject, externalApiClientId))
                {
                    throw new HttpResponseException(
                        new IdTokenValidationError(
                            idTokenObject,
                            IdTokenSource.AuthRedirect,
                            IdTokenValidationErrorType.SubjectClientIdMismatch));
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(idTokenSubClaimType), idTokenSubClaimType, null);
        }

        // Validate ID token code hash claim
        string codeHash = ComputeHash(code);
        if (!string.Equals(idTokenObject.CodeHash, codeHash))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(
                    idTokenObject,
                    IdTokenSource.AuthRedirect,
                    IdTokenValidationErrorType.CodeHashMismatch));
        }

        // Validate ID token state hash claim
        string stateHash = ComputeHash(state);
        if (!string.Equals(idTokenObject.StateHash, stateHash))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(
                    idTokenObject,
                    IdTokenSource.AuthRedirect,
                    IdTokenValidationErrorType.StateHashMismatch));
        }

        return (outputExternalApiUserId, idTokenObject.Acr, idTokenObject.AuthTime);
    }

    public async Task<TokenEndpointResponse> PostClientCredentialsGrantAsync(
        string? requestScope,
        OBSealKey obSealKey,
        TokenEndpointAuthMethodSupportedValues tokenEndpointAuthMethod,
        string tokenEndpoint,
        string externalApiClientId,
        string? externalApiClientSecret,
        JsonSerializerSettings? jsonSerializerSettings,
        ClientCredentialsGrantPostCustomBehaviour? clientCredentialsGrantPostCustomBehaviour,
        IApiClient mtlsApiClient,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        Dictionary<string, JsonNode?>? extraClientAssertionClaims = null,
        bool includeClientIdWithPrivateKeyJwt = false,
        JwsAlgorithm? jwsAlgorithm = null)
    {
        var keyValuePairs = new Dictionary<string, string> { { "grant_type", "client_credentials" } };

        if (requestScope is not null)
        {
            keyValuePairs["scope"] = requestScope;
        }

        if (tokenEndpointAuthMethod is TokenEndpointAuthMethodSupportedValues.PrivateKeyJwt)
        {
            string jwt = CreateClientAssertionJwt(
                obSealKey,
                externalApiClientId,
                tokenEndpoint,
                _instrumentationClient,
                jwsAlgorithm,
                extraClientAssertionClaims ?? new Dictionary<string, JsonNode?>());

            // Add parameters
            keyValuePairs["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            keyValuePairs["client_assertion"] = jwt;

            if (includeClientIdWithPrivateKeyJwt)
            {
                keyValuePairs["client_id"] = externalApiClientId;
            }
        }

        if (tokenEndpointAuthMethod is TokenEndpointAuthMethodSupportedValues.ClientSecretPost)
        {
            keyValuePairs["client_id"] = externalApiClientId;
            keyValuePairs["client_secret"] = externalApiClientSecret!;
        }

        TokenEndpointResponse response =
            await PostGrantAsync(
                keyValuePairs,
                tokenEndpointAuthMethod,
                tokenEndpoint,
                externalApiClientId,
                externalApiClientSecret,
                jsonSerializerSettings,
                bankProfileForTppReportingMetrics,
                mtlsApiClient,
                requestScope,
                clientCredentialsGrantPostCustomBehaviour);

        // Validate response ID token
        if (response.IdToken is not null)
        {
            throw new InvalidOperationException("Parameter id_token received when using client credentials grant.");
        }

        // Validate response refresh token
        bool unexpectedResponseRefreshTokenMayBePresent =
            clientCredentialsGrantPostCustomBehaviour?.UnexpectedResponseRefreshTokenMayBePresent ?? false;
        if (!unexpectedResponseRefreshTokenMayBePresent &&
            response.RefreshToken is not null)
        {
            throw new InvalidOperationException(
                "Did not expect but received refresh token when using client credentials grant.");
        }
        return response;
    }

    public async Task<(TokenEndpointResponse response, Acr? acr, DateTimeOffset? authTime)> PostAuthCodeGrantAsync(
        string authCode,
        string redirectUrl,
        string bankIssuerUrl,
        string externalApiClientId,
        string? externalApiClientSecret,
        string externalApiConsentId,
        string? externalApiUserId,
        string expectedNonce,
        string requestScope,
        OBSealKey obSealKey,
        string jwksUri,
        TokenEndpointAuthMethodSupportedValues tokenEndpointAuthMethod,
        string tokenEndpoint,
        bool supportsSca,
        bool expectRefreshToken,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        string? codeVerifier,
        JsonSerializerSettings? jsonSerializerSettings,
        AuthCodeGrantPostCustomBehaviour? authCodeGrantPostCustomBehaviour,
        JwksGetCustomBehaviour? jwksGetCustomBehaviour,
        IApiClient mtlsApiClient,
        IdTokenProcessingCustomBehaviour? baseIdTokenProcessingCustomBehaviour)
    {
        bool useOpenIdConnect = requestScope.Split(' ').ToList().Contains("openid");

        var keyValuePairs = new Dictionary<string, string>
        {
            { "grant_type", "authorization_code" },
            { "redirect_uri", redirectUrl },
            { "code", authCode }
        };

        bool useScopeInRequest = authCodeGrantPostCustomBehaviour?.UseScopeInRequest ?? false;
        if (useScopeInRequest)
        {
            keyValuePairs["scope"] = requestScope;
        }

        if (codeVerifier is not null)
        {
            keyValuePairs["code_verifier"] = codeVerifier;
        }

        if (tokenEndpointAuthMethod is
            TokenEndpointAuthMethodSupportedValues.PrivateKeyJwt)
        {
            string jwt = CreateClientAssertionJwt(
                obSealKey,
                externalApiClientId,
                tokenEndpoint,
                _instrumentationClient,
                null,
                new Dictionary<string, JsonNode?>());

            // Add parameters
            keyValuePairs["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            keyValuePairs["client_assertion"] = jwt;
        }

        if (tokenEndpointAuthMethod is TokenEndpointAuthMethodSupportedValues.ClientSecretPost)
        {
            keyValuePairs["client_id"] = externalApiClientId;
            keyValuePairs["client_secret"] = externalApiClientSecret!;
        }

        TokenEndpointResponse response = await PostGrantAsync(
            keyValuePairs,
            tokenEndpointAuthMethod,
            tokenEndpoint,
            externalApiClientId,
            externalApiClientSecret,
            jsonSerializerSettings,
            bankProfileForTppReportingMetrics,
            mtlsApiClient,
            requestScope,
            authCodeGrantPostCustomBehaviour);

        // Validate response refresh token
        if (expectRefreshToken)
        {
            bool expectedResponseRefreshTokenMayBeAbsent =
                authCodeGrantPostCustomBehaviour?.ExpectedResponseRefreshTokenMayBeAbsent ?? false;
            if (!expectedResponseRefreshTokenMayBeAbsent &&
                response.RefreshToken is null)
            {
                throw new Exception("Expected and did not receive refresh token when using auth code grant.");
            }
        }
        else
        {
            bool unexpectedResponseRefreshTokenMayBePresent =
                authCodeGrantPostCustomBehaviour?.UnexpectedResponseRefreshTokenMayBePresent ?? false;
            if (!unexpectedResponseRefreshTokenMayBePresent &&
                response.RefreshToken is not null)
            {
                throw new Exception("Did not expect but received refresh token when using auth code grant.");
            }
        }

        // Validate response ID token
        Acr? acr = null;
        DateTimeOffset? authTime = null;
        if (response.IdToken is null)
        {
            // Check valid to not get ID token
            if (useOpenIdConnect)
            {
                throw new InvalidOperationException("Parameter id_token not received when using Open ID Connect.");
            }
        }
        else
        {
            // Check valid to get ID token
            if (!useOpenIdConnect)
            {
                throw new InvalidOperationException("Parameter id_token received when not using Open ID Connect.");
            }

            // Perform validation
            (acr, authTime) = await ValidateIdTokenTokenEndpoint(
                response.IdToken,
                response.AccessToken,
                authCodeGrantPostCustomBehaviour?.IdTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour,
                jwksUri,
                jwksGetCustomBehaviour,
                bankIssuerUrl,
                externalApiClientId,
                externalApiConsentId,
                expectedNonce,
                bankProfileForTppReportingMetrics,
                supportsSca,
                externalApiUserId,
                IdTokenSource.AuthCodeGrant);
        }

        return (response, acr, authTime);
    }

    public async Task<TokenEndpointResponse> PostRefreshTokenGrantAsync(
        string refreshToken,
        string bankIssuerUrl,
        string externalApiClientId,
        string? externalApiClientSecret,
        string externalApiConsentId,
        string? externalApiUserId,
        string expectedNonce,
        string refreshTokenScope,
        OBSealKey obSealKey,
        string jwksUri,
        TokenEndpointAuthMethodSupportedValues tokenEndpointAuthMethod,
        string tokenEndpoint,
        bool supportsSca,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        JsonSerializerSettings? jsonSerializerSettings,
        RefreshTokenGrantPostCustomBehaviour? refreshTokenGrantPostCustomBehaviour,
        JwksGetCustomBehaviour? jwksGetCustomBehaviour,
        IApiClient mtlsApiClient,
        IdTokenProcessingCustomBehaviour? baseIdTokenProcessingCustomBehaviour)
    {
        bool useOpenIdConnect = refreshTokenScope.Split(' ').ToList().Contains("openid");

        var keyValuePairs = new Dictionary<string, string>
        {
            { "grant_type", "refresh_token" },
            { "refresh_token", refreshToken }
        };

        bool useScopeInRequest = refreshTokenGrantPostCustomBehaviour?.UseScopeInRequest ?? false;
        if (useScopeInRequest)
        {
            keyValuePairs["scope"] = refreshTokenScope;
        }

        if (tokenEndpointAuthMethod is
            TokenEndpointAuthMethodSupportedValues.PrivateKeyJwt)
        {
            string jwt = CreateClientAssertionJwt(
                obSealKey,
                externalApiClientId,
                tokenEndpoint,
                _instrumentationClient,
                null,
                new Dictionary<string, JsonNode?>());

            // Add parameters
            keyValuePairs["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            keyValuePairs["client_assertion"] = jwt;
        }

        if (tokenEndpointAuthMethod is TokenEndpointAuthMethodSupportedValues.ClientSecretPost)
        {
            keyValuePairs["client_id"] = externalApiClientId;
            keyValuePairs["client_secret"] = externalApiClientSecret!;
        }

        TokenEndpointResponse response = await PostGrantAsync(
            keyValuePairs,
            tokenEndpointAuthMethod,
            tokenEndpoint,
            externalApiClientId,
            externalApiClientSecret,
            jsonSerializerSettings,
            bankProfileForTppReportingMetrics,
            mtlsApiClient,
            refreshTokenScope,
            refreshTokenGrantPostCustomBehaviour);

        // Validate response ID token
        if (response.IdToken is null)
        {
            // Check valid to not get ID token
            bool idTokenMayBeAbsent = refreshTokenGrantPostCustomBehaviour?.IdTokenMayBeAbsent ?? false;
            if (useOpenIdConnect && !idTokenMayBeAbsent)
            {
                throw new InvalidOperationException("Parameter id_token not received when using Open ID Connect.");
            }
        }
        else
        {
            // Check valid to get ID token
            if (!useOpenIdConnect)
            {
                throw new InvalidOperationException("Parameter id_token received when not using Open ID Connect.");
            }

            // Perform validation
            await ValidateIdTokenTokenEndpoint(
                response.IdToken,
                response.AccessToken,
                refreshTokenGrantPostCustomBehaviour?.IdTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour,
                jwksUri,
                jwksGetCustomBehaviour,
                bankIssuerUrl,
                externalApiClientId,
                externalApiConsentId,
                expectedNonce,
                bankProfileForTppReportingMetrics,
                supportsSca,
                externalApiUserId,
                IdTokenSource.RefreshTokenGrant);
        }

        return response;
    }

    public TimeSpan GetTokenAdjustedDuration(int expiresInSeconds)
    {
        const int tokenEarlyExpiryIntervalInSeconds =
            10; // margin to allow for time required to obtain token and later to present token
        int tokenExpiryRelativeToNow = expiresInSeconds - tokenEarlyExpiryIntervalInSeconds;
        if (tokenExpiryRelativeToNow < 0)
        {
            throw new InvalidOperationException("Negative token expiry value encountered.");
        }

        return TimeSpan.FromSeconds(tokenExpiryRelativeToNow);
    }

    private static void ValidateRequestScope(bool useOpenIdConnect, string requestScope)
    {
        if (useOpenIdConnect)
        {
            List<string> scopeList = requestScope.Split(' ').ToList();
            if (!scopeList.Contains("openid"))
            {
                throw new InvalidOperationException("When using Open ID Connect, grant scope must include 'openid'");
            }
        }
    }

    private static string CreateClientAssertionJwt(
        OBSealKey obSealKey,
        string externalApiClientId,
        string tokenEndpoint,
        IInstrumentationClient instrumentationClient,
        JwsAlgorithm? jwsAlgorithm,
        Dictionary<string, JsonNode?> extraClaims)
    {
        ArgumentNullException.ThrowIfNull(extraClaims);

        // Create JWT
        var claims = new JsonObject(extraClaims)
        {
            ["iss"] = externalApiClientId,
            ["sub"] = externalApiClientId,
            ["aud"] = tokenEndpoint,
            ["jti"] = Guid.NewGuid().ToString(),
            ["iat"] = DateTimeOffset.Now.ToUnixTimeSeconds(),
            ["exp"] = DateTimeOffset.UtcNow.AddSeconds(300).ToUnixTimeSeconds()
        };
        string payloadJson = claims.ToJsonString();
        string jwt = JwtFactory.CreateJwt(
            JwtFactory.GetDefaultJwtHeaders(obSealKey.KeyId),
            payloadJson,
            obSealKey.Key,
            jwsAlgorithm);
        StringBuilder requestTraceSb = new StringBuilder()
            .AppendLine("#### JWT (Client Auth)")
            .Append(jwt);
        instrumentationClient.Trace(requestTraceSb.ToString());
        return jwt;
    }

    private void ValidateIdTokenCommon(
        IdTokenBase idToken,
        string bankIssuerUrl,
        string externalApiClientId,
        string externalApiConsentId,
        string expectedNonce,
        bool supportsSca,
        IdTokenProcessingCustomBehaviour? idTokenProcessingCustomBehaviour,
        IdTokenProcessingCustomBehaviour? baseIdTokenProcessingCustomBehaviour,
        IdTokenSource idTokenSource)
    {
        if (idToken.Exp < DateTimeOffset.UtcNow)
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.IdTokenExpired));
        }

        bool idTokenMayNotHaveConsentIdClaim =
            IdTokenProcessingCustomBehaviour.GetIdTokenMayNotHaveConsentIdClaim(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        if (!idTokenMayNotHaveConsentIdClaim &&
            idToken.ConsentId is null)
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.ConsentIdMissing));
        }
        if (idToken.ConsentId is not null &&
            !string.Equals(idToken.ConsentId, externalApiConsentId))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.ConsentIdMismatch));
        }

        bool idTokenMayNotHaveNonceClaim =
            IdTokenProcessingCustomBehaviour.GetIdTokenMayNotHaveNonceClaim(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        if (!idTokenMayNotHaveNonceClaim &&
            idToken.Nonce is null)
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.NonceMissing));
        }

        if (idToken.Nonce is not null &&
            !string.Equals(idToken.Nonce, expectedNonce))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.NonceMismatch));
        }

        bool idTokenMayNotHaveAuthTimeClaim =
            IdTokenProcessingCustomBehaviour.GetIdTokenMayNotHaveAuthTimeClaim(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        if (!idTokenMayNotHaveAuthTimeClaim &&
            idToken.AuthTime is null)
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.AuthTimeMissing));
        }

        bool idTokenMayNotHaveAcrClaim =
            IdTokenProcessingCustomBehaviour.GetIdTokenMayNotHaveAcrClaim(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        if (!idTokenMayNotHaveAcrClaim &&
            idToken.Acr is null)
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.AcrMissing));
        }

        bool doNotValidateIdTokenAcrClaim =
            IdTokenProcessingCustomBehaviour.GetDoNotValidateIdTokenAcrClaim(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        if (idToken.Acr is not null)
        {
            if (supportsSca &&
                idToken.Acr is not Acr.Sca &&
                !doNotValidateIdTokenAcrClaim)
            {
                throw new HttpResponseException(
                    new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.AcrMismatch));
            }
        }

        string issClaim = IdTokenProcessingCustomBehaviour.GetIssClaim(
            idTokenProcessingCustomBehaviour,
            baseIdTokenProcessingCustomBehaviour) ?? bankIssuerUrl;
        if (!string.Equals(idToken.Issuer, issClaim))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.IssuerMismatch));
        }

        if (!string.Equals(idToken.Audience, externalApiClientId))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.AudienceMismatch));
        }
    }

    private async Task<Jwks> GetJwksAsync(
        string jwksUrl,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        bool responseHasNoRootProperty)
    {
        var uri = new Uri(jwksUrl);

        HttpRequestBuilder message = new HttpRequestBuilder()
            .SetMethod(HttpMethod.Get)
            .SetUri(uri);

        TppReportingRequestInfo? tppReportingRequestInfo = bankProfileForTppReportingMetrics is not null
            ? new TppReportingRequestInfo
            {
                EndpointDescription = "GET {JwksUri}",
                BankProfile = bankProfileForTppReportingMetrics.Value
            }
            : null;

        Jwks jwks = responseHasNoRootProperty
            ? new Jwks
            {
                Keys = (await message.SendExpectingJsonResponseAsync<List<JsonWebKey>>(
                    _apiClient,
                    tppReportingRequestInfo,
                    null,
                    true)).response
            }
            : (await message.SendExpectingJsonResponseAsync<Jwks>(
                _apiClient,
                tppReportingRequestInfo,
                null,
                true)).response;

        return jwks;
    }

    private async Task<(Acr? Acr, DateTimeOffset? AuthTime)> ValidateIdTokenTokenEndpoint(
        string idTokenEncoded,
        string accessToken,
        IdTokenProcessingCustomBehaviour? idTokenProcessingCustomBehaviour,
        IdTokenProcessingCustomBehaviour? baseIdTokenProcessingCustomBehaviour,
        string jwksUri,
        JwksGetCustomBehaviour? jwksGetCustomBehaviour,
        string bankIssuerUrl,
        string externalApiClientId,
        string externalApiConsentId,
        string expectedNonce,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        bool supportsSca,
        string? externalApiUserId,
        IdTokenSource idTokenSource)
    {
        // Check for empty token
        if (string.IsNullOrEmpty(idTokenEncoded))
        {
            throw new InvalidOperationException("Parameter id_token is empty string.");
        }

        // Decode and deserialise ID token
        var idToken = await DeserialiseIdToken<IdTokenTokenEndpoint>(
            idTokenEncoded,
            idTokenProcessingCustomBehaviour,
            baseIdTokenProcessingCustomBehaviour,
            jwksUri,
            bankProfileForTppReportingMetrics,
            jwksGetCustomBehaviour);

        ValidateIdTokenCommon(
            idToken,
            bankIssuerUrl,
            externalApiClientId,
            externalApiConsentId,
            expectedNonce,
            supportsSca,
            idTokenProcessingCustomBehaviour,
            baseIdTokenProcessingCustomBehaviour,
            idTokenSource);

        // Validate ID token subject claim
        if (string.IsNullOrEmpty(idToken.Subject))
        {
            throw new HttpResponseException(
                new IdTokenValidationError(idToken, idTokenSource, IdTokenValidationErrorType.SubjectEmpty));
        }
        IdTokenSubClaimType idTokenSubClaimType =
            IdTokenProcessingCustomBehaviour.GetIdTokenSubClaimType(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        switch (idTokenSubClaimType)
        {
            case IdTokenSubClaimType.EndUserId:
                if (externalApiUserId is null)
                {
                    throw new HttpResponseException(
                        new IdTokenValidationError(
                            idToken,
                            idTokenSource,
                            IdTokenValidationErrorType.SubjectEndUserIdNotFound));
                }

                if (!string.Equals(idToken.Subject, externalApiUserId))
                {
                    throw new HttpResponseException(
                        new IdTokenValidationError(
                            idToken,
                            idTokenSource,
                            IdTokenValidationErrorType.SubjectEndUserIdMismatch));
                }

                break;
            case IdTokenSubClaimType.ConsentId:
                if (!string.Equals(idToken.Subject, externalApiConsentId))
                {
                    throw new HttpResponseException(
                        new IdTokenValidationError(
                            idToken,
                            idTokenSource,
                            IdTokenValidationErrorType.SubjectConsentIdMismatch));
                }

                break;
            case IdTokenSubClaimType.ClientId:
                if (!string.Equals(idToken.Subject, externalApiClientId))
                {
                    throw new HttpResponseException(
                        new IdTokenValidationError(
                            idToken,
                            idTokenSource,
                            IdTokenValidationErrorType.SubjectClientIdMismatch));
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(idTokenSubClaimType), idTokenSubClaimType, null);
        }

        // Validate ID token access token hash claim
        if (idToken.AccessTokenHash is not null)
        {
            string accessTokenHash = ComputeHash(accessToken);
            if (!string.Equals(idToken.AccessTokenHash, accessTokenHash))
            {
                throw new HttpResponseException(
                    new IdTokenValidationError(
                        idToken,
                        idTokenSource,
                        IdTokenValidationErrorType.AccessTokenHashMismatch));
            }
        }

        return (idToken.Acr, idToken.AuthTime);
    }

    private async Task<TIdToken> DeserialiseIdToken<TIdToken>(
        string idTokenEncoded,
        IdTokenProcessingCustomBehaviour? idTokenProcessingCustomBehaviour,
        IdTokenProcessingCustomBehaviour? baseIdTokenProcessingCustomBehaviour,
        string jwksUri,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        JwksGetCustomBehaviour? jwksGetCustomBehaviour)
    {
        // Decode ID token
        bool jwksGetResponseHasNoRootProperty =
            jwksGetCustomBehaviour?.ResponseHasNoRootProperty ?? false;
        string idTokenDecoded = await DecodeIdTokenAsync(
            jwksUri,
            jwksGetResponseHasNoRootProperty,
            idTokenEncoded,
            bankProfileForTppReportingMetrics);

        // Deserialise IT token claims
        var optionsDict = new Dictionary<JsonConverterLabel, int>();
        DateTimeOffsetUnixConverterEnum? idTokenExpirationTimeClaimJsonConverter =
            IdTokenProcessingCustomBehaviour.GetIdTokenExpirationTimeClaimJsonConverter(
                idTokenProcessingCustomBehaviour,
                baseIdTokenProcessingCustomBehaviour);
        if (idTokenExpirationTimeClaimJsonConverter is not null)
        {
            optionsDict.Add(
                JsonConverterLabel.IdTokenExpirationTimeClaim,
                (int) idTokenExpirationTimeClaimJsonConverter);
        }
        var jsonSerializerSettings =
            new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore,
#pragma warning disable SYSLIB0050 // see https://github.com/JamesNK/Newtonsoft.Json/issues/2953
                Context = new StreamingContext(
                    StreamingContextStates.All,
                    optionsDict)
#pragma warning restore SYSLIB0050
            };

        TIdToken idToken =
            JsonConvert.DeserializeObject<TIdToken>(
                idTokenDecoded,
                jsonSerializerSettings) ??
            throw new Exception("Can't deserialise ID token.");
        return idToken;
    }

    private async Task<string> DecodeIdTokenAsync(
        string jwksUri,
        bool jwksGetResponseHasNoRootProperty,
        string idTokenEncoded,
        BankProfileEnum? bankProfileForTppReportingMetrics)
    {
        string idTokenDecoded;
        // Get and validate ID token headers
        IDictionary<string, object>? headers = JWT.Headers(idTokenEncoded);
        string kId;
        string algName;
        try
        {
            kId = (string) headers["kid"];
        }
        catch
        {
            throw new Exception("Cannot get key ID from ID token header.");
        }

        try
        {
            algName = (string) headers["alg"];
        }
        catch
        {
            throw new Exception("Cannot get alg from ID token header.");
        }

        if (!string.Equals(algName, "PS256", StringComparison.Ordinal))
        {
            throw new Exception("Invalid alg in ID token header (should be PS256).");
        }

        // Get and validate Json Web Key
        Jwks jwks = await GetJwksAsync(
            jwksUri,
            bankProfileForTppReportingMetrics,
            jwksGetResponseHasNoRootProperty);
        JsonWebKey jsonWebKey =
            jwks.Keys.SingleOrDefault(x => x.KId == kId) ??
            throw new Exception($"No Jwks found with key ID {kId}");
        if ((jsonWebKey.Alg ?? JsonWebKeyAlg.Ps256) != JsonWebKeyAlg.Ps256)
        {
            throw new Exception("JSON web key has invalid alg.");
        }

        if (jsonWebKey.KeyType != JsonWebKeyType.Rsa)
        {
            throw new Exception("JSON web key has invalid key type.");
        }

        if (jsonWebKey.Use != JsonWebKeyUse.Signing)
        {
            throw new Exception("JSON web key has invalid use field.");
        }

        // Decode ID token including signature validation
        var rsaKey = new Jwk(jsonWebKey.RsaExponent, jsonWebKey.RsaModulus);
        try
        {
            idTokenDecoded = JWT.Decode(
                idTokenEncoded,
                rsaKey,
                JwsAlgorithm.PS256);
        }
        catch
        {
            throw new Exception("Invalid ID token signature.");
        }

        return idTokenDecoded;
    }

    private static string ComputeHash(string input)
    {
        using var mySha = SHA256.Create();
        byte[] hashValue = mySha.ComputeHash(Encoding.UTF8.GetBytes(input));
        return Base64UrlEncoder.Encode(hashValue, 0, 16);
    }

    private async Task<TokenEndpointResponse> PostGrantAsync(
        Dictionary<string, string> keyValuePairs,
        TokenEndpointAuthMethodSupportedValues tokenEndpointAuthMethod,
        string tokenEndpoint,
        string externalApiClientId,
        string? externalApiClientSecret,
        JsonSerializerSettings? responseJsonSerializerSettings,
        BankProfileEnum? bankProfileForTppReportingMetrics,
        IApiClient mtlsApiClient,
        string? implicitOrExplicitRequestScope,
        GrantPostCustomBehaviour? grantPostCustomBehaviour)
    {
        // POST grant to token endpoint
        var uri = new Uri(tokenEndpoint);
        IPostRequestProcessor<Dictionary<string, string>> postRequestProcessor =
            new AuthGrantPostRequestProcessor<Dictionary<string, string>>(
                externalApiClientId,
                externalApiClientSecret,
                tokenEndpointAuthMethod);
        TppReportingRequestInfo? tppReportingRequestInfo = bankProfileForTppReportingMetrics is not null
            ? new TppReportingRequestInfo
            {
                EndpointDescription = "POST {TokenEndpoint}",
                BankProfile = bankProfileForTppReportingMetrics.Value
            }
            : null;
        (TokenEndpointResponse response, _) = await postRequestProcessor.PostAsync<TokenEndpointResponse>(
            uri,
            null,
            keyValuePairs,
            tppReportingRequestInfo,
            null,
            responseJsonSerializerSettings,
            mtlsApiClient);

        // Validate response "token_type"
        bool responseTokenTypeCaseMayBeIncorrect =
            grantPostCustomBehaviour?.ResponseTokenTypeCaseMayBeIncorrect ?? false;
        StringComparison stringComparison = responseTokenTypeCaseMayBeIncorrect
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(response.TokenType, "Bearer", stringComparison))
        {
            throw new InvalidDataException("Received access token with token type not equal to Bearer.");
        }

        // Validate response "scope"
        bool responseScopeMayIncludeExtraValues =
            grantPostCustomBehaviour?.ResponseScopeMayIncludeExtraValues ?? false;
        bool responseScopeEmptyTreatedAsNull = grantPostCustomBehaviour?.ResponseScopeEmptyTreatedAsNull ?? false;
        if (implicitOrExplicitRequestScope is not null)
        {
            if (response.Scope is null ||
                (responseScopeEmptyTreatedAsNull && response.Scope == string.Empty))
            {
                // Assume response (token) scope matches request scope
                response.Scope = implicitOrExplicitRequestScope;
            }
            else
            {
                // Check response scope against request scope
                string[] requestScopeArray = implicitOrExplicitRequestScope.Split(" ");
                string[] responseScopeArray = response.Scope.Split(" ");

                // Check for missing values
                string[] missingScopeValues = requestScopeArray.Except(responseScopeArray).ToArray();
                if (missingScopeValues.Any())
                {
                    throw new InvalidOperationException(
                        $"Access token scope does not contain expected values {missingScopeValues}.");
                }

                // Check for extra values
                string[] extraScopeValues = responseScopeArray.Except(requestScopeArray).ToArray();
                if (!responseScopeMayIncludeExtraValues &&
                    extraScopeValues.Any())
                {
                    throw new InvalidOperationException(
                        $"Access token scope contains extra values {extraScopeValues}.");
                }
            }
        }
        else
        {
            // Perform basic validation on response scope
            if (response.Scope == string.Empty)
            {
                if (responseScopeEmptyTreatedAsNull)
                {
                    response.Scope = null;
                }
                else
                {
                    throw new InvalidOperationException("Received access token with scope set to empty string.");
                }
            }
        }

        return response;
    }
}
