using BillingEngine.Application.Commands.Customers.CreateCustomer;
using MediatR;
using System.Security.Claims;

namespace BillingEngine.API.Endpoints;

public static class CustomerEndpoints
{
    private record CreateCustomerRequest(string Name, string Email, string Document);

    public static void MapCustomerEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/customers")
            .WithTags("Customers")
            .RequireAuthorization(policy => policy.RequireRole("user"));

        // userId extracted from JWT sub claim — each customer belongs to exactly one user.
        group.MapPost("/", async (
            CreateCustomerRequest body,
            HttpContext http,
            IMediator mediator) =>
        {
            if (!TryGetUserId(http, out var userId))
                return Results.Unauthorized();

            var id = await mediator.Send(
                new CreateCustomerCommand(userId, body.Name, body.Email, body.Document));

            return Results.Created($"/customers/{id}", new { id });
        })
        .WithName("CreateCustomer")
        .WithSummary("7️⃣ Cria um cliente (customer)")
        .WithDescription(
            "Passo 7 de 10. `document` é criptografado (AES-256-GCM) antes de salvar, pode " +
            "usar qualquer número fictício — não é validado como CPF/CNPJ real. Copie o " +
            "`id` da resposta: vai usar como `customerId` no Passo 8 (criar assinatura).")
        .Produces(201)
        .ProducesValidationProblem(422)
        .Produces(401);
    }

    private static bool TryGetUserId(HttpContext http, out Guid userId)
    {
        var sub = http.User.FindFirstValue(ClaimTypes.NameIdentifier)
               ?? http.User.FindFirstValue("sub");
        return Guid.TryParse(sub, out userId);
    }
}
