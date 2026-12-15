using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace BillingEngine.API.Swagger;

// Swashbuckle otherwise lists tag groups in whatever order ApiExplorer happens to produce
// them, which does not match the order someone actually has to call them in. This pins the
// groups to the real step-by-step flow: login first, then look at what plans exist, then
// create the customer and subscription that use them, then charge.
public sealed class FlowOrderDocumentFilter : IDocumentFilter
{
    private static readonly string[] Order = ["Auth", "Plans", "Customers", "Subscriptions", "Billing"];

    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        swaggerDoc.Tags = Order
            .Select(name => swaggerDoc.Tags.FirstOrDefault(t => t.Name == name) ?? new OpenApiTag { Name = name })
            .ToList();
    }
}
