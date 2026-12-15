using BillingEngine.Application.Commands.Billing.TriggerBilling;
using BillingEngine.Application.Queries.GetBillingAttempts;
using MediatR;
using System.Security.Claims;

namespace BillingEngine.API.Endpoints;

public static class BillingEndpoints
{
    public static void MapBillingEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/billing")
            .WithTags("Billing")
            .RequireAuthorization(policy => policy.RequireRole("user"));

        // userId extracted from JWT for IDOR: only the owner of the subscription
        // can trigger a charge against it.
        group.MapPost("/charge/{subscriptionId:guid}", async (
            Guid subscriptionId,
            HttpContext http,
            IMediator mediator) =>
        {
            if (!TryGetUserId(http, out var userId))
                return Results.Unauthorized();

            await mediator.Send(new TriggerBillingCommand(subscriptionId, userId));
            return Results.Accepted();
        })
        .WithName("TriggerBilling")
        .WithSummary("9️⃣ Dispara cobrança de uma assinatura")
        .WithDescription(
            "Passo 9 de 10. Cole o `subscriptionId` do Passo 8 na URL (sem corpo). Resposta " +
            "`202 Accepted` significa \"aceito para processar\", não \"já cobrado\" — quem " +
            "processa de fato é o Worker, de forma assíncrona (consome a fila do " +
            "RabbitMQ). Veja o resultado no Passo 10. Idempotente: chamar de novo no mesmo " +
            "dia para a mesma assinatura não cria cobrança duplicada.")
        .Produces(202)
        .Produces(400)
        .Produces(401)
        .Produces(404);

        // userId extracted from JWT for IDOR: only the owner of the subscription
        // can view its billing attempts.
        group.MapGet("/{subscriptionId:guid}/attempts", async (
            Guid subscriptionId,
            HttpContext http,
            IMediator mediator) =>
        {
            if (!TryGetUserId(http, out var userId))
                return Results.Unauthorized();

            var attempts = await mediator.Send(
                new GetBillingAttemptsQuery(subscriptionId, userId));
            return Results.Ok(attempts);
        })
        .WithName("GetBillingAttempts")
        .WithSummary("🔟 Lista tentativas de cobrança de uma assinatura")
        .WithDescription(
            "Passo 10 de 10 — o resultado final. Cole o mesmo `subscriptionId` do Passo 9. " +
            "Se aparecer vazio, aguarde alguns segundos e execute de novo: o Worker ainda " +
            "pode estar processando a fila. Cada tentativa mostra o status (ex: Paid, " +
            "Failed) e o motivo. Retorna 404 (não 403) quando a assinatura é de outro " +
            "usuário, para não revelar se o recurso existe.")
        .Produces(200)
        .Produces(401)
        .Produces(404);
    }

    private static bool TryGetUserId(HttpContext http, out Guid userId)
    {
        var sub = http.User.FindFirstValue(ClaimTypes.NameIdentifier)
               ?? http.User.FindFirstValue("sub");
        return Guid.TryParse(sub, out userId);
    }
}
