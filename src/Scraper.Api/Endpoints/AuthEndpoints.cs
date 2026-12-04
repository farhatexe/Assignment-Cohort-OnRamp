using Scraper.Api.Auth;

namespace Scraper.Api.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/auth/token", async (LoginRequest request, UserService users, TokenService tokens, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.UserName) || string.IsNullOrEmpty(request.Password))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["credentials"] = ["userName and password are required"] });
                }

                var user = await users.ValidateAsync(request.UserName, request.Password, ct);
                if (user is null)
                {
                    return Results.Problem("Invalid user name or password.", statusCode: StatusCodes.Status401Unauthorized);
                }

                var (token, expires) = tokens.Create(user);
                return Results.Ok(new LoginResponse(token, user.UserName, user.Role, expires));
            })
            .AllowAnonymous()
            .WithTags("Auth")
            .WithSummary("Log in and get a bearer token")
            .Produces<LoginResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);
    }
}
