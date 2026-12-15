using BillingEngine.Application.Queries.GetAllPlans;
using MediatR;

namespace BillingEngine.API.Endpoints;

public static class PlanEndpoints
{
    public static void MapPlanEndpoints(this WebApplication app)
    {
        app.MapGet("/plans", async (IMediator mediator, CancellationToken ct) =>
        {
            var plans = await mediator.Send(new GetAllPlansQuery(), ct);
            return Results.Ok(plans);
        })
        .WithName("GetAllPlans")
        .WithSummary("6️⃣ Lista todos os planos ativos")
        .WithDescription(
            "Passo 6 de 10. Já vêm cadastrados de fábrica, não precisa criar nenhum: " +
            "Basic ($9.99/30d), Pro ($29.99/30d) e Enterprise ($299.99/365d). " +
            "Execute sem corpo e copie o `id` de um deles — vai usar no Passo 8 " +
            "(criar assinatura).")
        .WithTags("Plans")
        .RequireAuthorization(policy => policy.RequireRole("user"))
        .Produces(200)
        .Produces(401);
    }
}
