using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using RuntimeLens.Abstractions;
using RuntimeLens.Attributes;

namespace RuntimeLens.AspNetCore.Filters;

/// <summary>
/// ASP.NET Core Action Filter that automatically intercepts methods annotated with [ProfileMethod].
/// </summary>
public sealed class ProfileMethodActionFilter : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var profileAttr = context.ActionDescriptor.EndpointMetadata.OfType<ProfileMethodAttribute>().FirstOrDefault();

        if (profileAttr is null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var engine = context.HttpContext.RequestServices.GetService<IRuntimeLens>();

        if (engine is null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var operationName = profileAttr.OperationName ?? context.ActionDescriptor.DisplayName ?? "Action";
        var category = profileAttr.Category ?? "API";

        using var scope = engine.StartScope(operationName, category);
        scope.AddTag("action.descriptor", context.ActionDescriptor.DisplayName ?? string.Empty);
        scope.AddTag("controller.name", context.Controller.GetType().Name);

        try
        {
            var resultContext = await next().ConfigureAwait(false);

            if (resultContext.Exception != null)
            {
                scope.TrackException(resultContext.Exception);
            }
        }
        catch (Exception ex)
        {
            scope.TrackException(ex);
            throw;
        }
    }
}
