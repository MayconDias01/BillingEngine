using BillingEngine.Application.Commands.Auth.Login;
using BillingEngine.Application.Commands.Auth.Refresh;
using BillingEngine.Application.Commands.Auth.Register;
using BillingEngine.Application.Commands.Auth.VerifyMfa;
using MediatR;
using System.Security.Claims;

namespace BillingEngine.API.Endpoints;

public static class AuthEndpoints
{
    private record VerifyMfaRequest(string Code);

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/auth").WithTags("Auth");

        group.MapPost("/register", async (RegisterCommand command, IMediator mediator) =>
        {
            var result = await mediator.Send(command);
            return Results.Created($"/auth/{result.UserId}", result);
        })
        .WithName("Register")
        .WithSummary("1️⃣ Registra um novo usuário")
        .WithDescription(
            "Passo 1 de 10 do fluxo completo (veja o topo desta página). " +
            "Cria a conta e devolve um `totpSecret` — guarde esse valor, ele é usado no " +
            "Passo 4 para gerar o código de 6 dígitos do MFA.")
        .AllowAnonymous()
        .RequireRateLimiting("auth")
        .Produces(201)
        .ProducesValidationProblem(422)
        .Produces(400);

        group.MapPost("/login", async (LoginCommand command, IMediator mediator) =>
        {
            var partialToken = await mediator.Send(command);
            return Results.Ok(new { partialToken });
        })
        .WithName("Login")
        .WithSummary("2️⃣ Autentica com e-mail e senha")
        .WithDescription(
            "Passo 2 de 10. Devolve um `partialToken` que só serve para confirmar o MFA no " +
            "Passo 4 — ele NÃO dá acesso aos outros endpoints ainda. Vale só 5 minutos, " +
            "então não demore para usá-lo.")
        .AllowAnonymous()
        .RequireRateLimiting("auth")
        .Produces(200)
        .ProducesValidationProblem(422)
        .Produces(400);

        // userId extracted from partial JWT sub claim — not from the request body —
        // to prevent IDOR: a user cannot verify MFA for a different account.
        group.MapPost("/mfa/verify", async (
            VerifyMfaRequest body,
            HttpContext http,
            IMediator mediator) =>
        {
            var sub = http.User.FindFirstValue(ClaimTypes.NameIdentifier)
                   ?? http.User.FindFirstValue("sub");

            if (!Guid.TryParse(sub, out var userId))
                return Results.Unauthorized();

            var tokenPair = await mediator.Send(new VerifyMfaCommand(userId, body.Code));
            return Results.Ok(tokenPair);
        })
        .WithName("VerifyMfa")
        .WithSummary("4️⃣ Verifica código TOTP e emite token de acesso")
        .WithDescription(
            "Passo 4 de 10. Antes de clicar Execute: (Passo 3) clique em Authorize no topo " +
            "da página e cole o `partialToken` do Passo 2 — sem escrever \"Bearer\" na " +
            "frente. O `code` aqui é o número de 6 dígitos gerado a partir do `totpSecret` " +
            "do Passo 1 (app autenticador, ou TOTP calculado manualmente). Sucesso devolve " +
            "`accessToken` (15 min) e `refreshToken` (7 dias) — troque o Authorize pelo " +
            "`accessToken` antes de seguir para os próximos endpoints (Passo 5).")
        .RequireAuthorization(policy => policy.RequireRole("mfa_pending"))
        .RequireRateLimiting("auth")
        .Produces(200)
        .Produces(400)
        .Produces(401);

        group.MapPost("/refresh", async (RefreshCommand command, IMediator mediator) =>
        {
            var tokenPair = await mediator.Send(command);
            return Results.Ok(tokenPair);
        })
        .WithName("RefreshToken")
        .WithSummary("🔁 Renova o par de tokens (opcional, fora do fluxo principal)")
        .WithDescription(
            "Use quando o `accessToken` expirar (depois de 15 min), para não ter que " +
            "refazer login + MFA. Envia o `refreshToken` e recebe um par novo. Cada " +
            "`refreshToken` só pode ser usado uma vez — reusar um já trocado revoga toda " +
            "a família de tokens por segurança (proteção contra roubo de token).")
        .AllowAnonymous()
        .RequireRateLimiting("auth")
        .Produces(200)
        .ProducesValidationProblem(422)
        .Produces(400);
    }
}
