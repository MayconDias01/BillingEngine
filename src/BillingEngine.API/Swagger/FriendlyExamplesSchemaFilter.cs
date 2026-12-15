using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace BillingEngine.API.Swagger;

// Replaces Swashbuckle's generic "string"/"string" placeholders with a ready-to-submit
// example for each request body, keyed by the C# type name. Goal: nobody testing the API
// by hand should ever have to guess a field name or value — Try it out should already have
// a valid payload, only the IDs need swapping for the ones copied from a previous step.
public sealed class FriendlyExamplesSchemaFilter : ISchemaFilter
{
    private static readonly Dictionary<string, IOpenApiAny> Examples = new()
    {
        ["RegisterCommand"] = new OpenApiObject
        {
            ["email"] = new OpenApiString("cliente@teste.com"),
            ["password"] = new OpenApiString("SenhaForte123!")
        },
        ["LoginCommand"] = new OpenApiObject
        {
            ["email"] = new OpenApiString("cliente@teste.com"),
            ["password"] = new OpenApiString("SenhaForte123!")
        },
        ["VerifyMfaRequest"] = new OpenApiObject
        {
            ["code"] = new OpenApiString("123456")
        },
        ["RefreshCommand"] = new OpenApiObject
        {
            ["refreshToken"] = new OpenApiString("COLE_AQUI_O_refreshToken_RECEBIDO_NO_LOGIN")
        },
        ["CreateCustomerRequest"] = new OpenApiObject
        {
            ["name"] = new OpenApiString("Cliente Teste"),
            ["email"] = new OpenApiString("cliente@teste.com"),
            ["document"] = new OpenApiString("12345678900")
        },
        ["CreateSubscriptionRequest"] = new OpenApiObject
        {
            ["customerId"] = new OpenApiString("COLE_AQUI_O_id_DO_PASSO_7_CRIAR_CLIENTE"),
            ["planId"] = new OpenApiString("COLE_AQUI_O_id_DO_PASSO_6_LISTAR_PLANOS"),
            ["gateway"] = new OpenApiString("Fake"),
            ["gatewayCustomerId"] = new OpenApiString("cus_teste_001"),
            ["gatewayPaymentMethodId"] = new OpenApiString("pm_teste_001")
        }
    };

    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        if (Examples.TryGetValue(context.Type.Name, out var example))
            schema.Example = example;
    }
}
