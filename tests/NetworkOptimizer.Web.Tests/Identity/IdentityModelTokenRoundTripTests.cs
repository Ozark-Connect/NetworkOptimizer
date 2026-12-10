using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Identity;

/// <summary>
/// Mixed Microsoft.IdentityModel versions build clean and fail only at runtime, when one package calls a
/// Base64UrlEncoder overload another no longer ships. These run the token paths sign-in uses, across both readers.
/// </summary>
public class IdentityModelTokenRoundTripTests
{
    private static readonly SymmetricSecurityKey Key = new(new byte[32] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32 });

    private static string CreateIdToken() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "https://idp.example.com",
        Audience = "network-optimizer",
        Subject = new ClaimsIdentity([new Claim("sub", "User1"), new Claim("email", "user1@example.com")]),
        Expires = DateTime.UtcNow.AddMinutes(5),
        SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
    });

    private static TokenValidationParameters Validation => new()
    {
        ValidIssuer = "https://idp.example.com",
        ValidAudience = "network-optimizer",
        IssuerSigningKey = Key,
    };

    [Fact]
    public async Task JsonWebTokenHandlerValidatesAnIdToken()
    {
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(CreateIdToken(), Validation);

        result.IsValid.Should().BeTrue(result.Exception?.ToString());
        result.ClaimsIdentity.FindFirst("email")!.Value.Should().Be("user1@example.com");
    }

    [Fact]
    public void JwtSecurityTokenHandlerReadsAndValidatesAnIdToken()
    {
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var token = CreateIdToken();

        handler.ReadJwtToken(token).Subject.Should().Be("User1");
        var principal = handler.ValidateToken(token, Validation, out _);
        principal.FindFirst("email")!.Value.Should().Be("user1@example.com");
    }
}
