using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Core.SecurityLayer.Encryptions;
using Core.SecurityLayer.Hashings;
using Core.SecurityLayer.JsonWebTokens.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Core.SecurityLayer.JsonWebTokens.Concretions;

/// <summary>Issue times and expirations come from <paramref name="timeProvider"/>, so they match the clock the API validates tokens against.</summary>
public class JwtTokenHelper(IOptions<TokenOption> tokenOptions, TimeProvider timeProvider) : IJwtTokenHelper
{
    private readonly TokenOption _tokenOptions = tokenOptions.Value;

    public AccessToken CreateToken(IEnumerable<Claim> claims)
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        DateTime accessTokenExpiration = now.AddMinutes(_tokenOptions.AccessTokenExpiration);
        SecurityKey securityKey = SecurityKeyHelper.CreateSecurityKey(_tokenOptions.SecurityKey);
        SigningCredentials signingCredentials = SigningCredentialHelper.CreateSigningCredentials(securityKey);

        JwtSecurityToken jwtSecurityToken = new(
            _tokenOptions.Issuer,
            _tokenOptions.Audience,
            expires: accessTokenExpiration,
            notBefore: now,
            claims: claims,
            signingCredentials: signingCredentials);

        JwtSecurityTokenHandler jwtSecurityTokenHandler = new();
        string token = jwtSecurityTokenHandler.WriteToken(jwtSecurityToken);

        return new AccessToken { Token = token, Expiration = accessTokenExpiration };
    }

    public RefreshTokenResult CreateRefreshToken()
    {
        string rawToken = SecureTokenGenerator.GenerateUrlSafeToken();
        DateTime expires = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(_tokenOptions.RefreshTokenTTL);
        return new RefreshTokenResult(rawToken, TokenHashingHelper.Hash(rawToken), expires);
    }
}
