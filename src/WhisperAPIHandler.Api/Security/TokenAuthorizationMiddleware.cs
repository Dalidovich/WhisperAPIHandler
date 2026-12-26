using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace WhisperAPIHandler.Api.Security;

public sealed class TokenAuthorizationMiddleware(RequestDelegate next, string token)
{
    private const string BearerScheme = "Bearer";
    private const string BasicScheme = "Basic";
    private const string TokenQueryParameter = "access_token";
    private static readonly StringValues Challenges = new([BearerScheme, $"{BasicScheme} realm=\"WhisperAPIHandler\", charset=\"UTF-8\""]);

    private readonly byte[] _token = Encoding.UTF8.GetBytes(token);
    private readonly byte[] _bearerParameter = Encoding.UTF8.GetBytes($" {token}".TrimEnd(' ', '\t'));

    public async Task InvokeAsync(HttpContext context)
    {
        if (IsAuthorized(context.Request))
        {
            await next(context);
            return;
        }

        context.Response.Headers.WWWAuthenticate = Challenges;
        await Results.Problem("A valid authorization token is required.", statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase) && Matches(header[BearerScheme.Length..], _bearerParameter))
        {
            return true;
        }

        if (TryReadBasicPassword(header, out var password) && Matches(password, _token))
        {
            return true;
        }

        return request.Query.TryGetValue(TokenQueryParameter, out var queryToken) && Matches(queryToken.ToString(), _token);
    }

    private static bool TryReadBasicPassword(string header, out string password)
    {
        password = string.Empty;
        if (!AuthenticationHeaderValue.TryParse(header, out var parsed)
            || !BasicScheme.Equals(parsed.Scheme, StringComparison.OrdinalIgnoreCase)
            || parsed.Parameter is null)
        {
            return false;
        }

        var decoded = new byte[parsed.Parameter.Length];
        if (!Convert.TryFromBase64String(parsed.Parameter, decoded, out var length))
        {
            return false;
        }

        var credentials = Encoding.UTF8.GetString(decoded, 0, length);
        var separator = credentials.IndexOf(':');
        if (separator < 0)
        {
            return false;
        }

        password = credentials[(separator + 1)..];
        return true;
    }

    private static bool Matches(string candidate, byte[] expected)
    {
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), expected);
    }
}
