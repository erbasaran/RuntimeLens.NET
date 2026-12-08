using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using RuntimeLens.Abstractions;
using RuntimeLens.Attributes;

namespace RuntimeLens.AspNetCore.Filters;

/// <summary>
/// ASP.NET Core Action Filter that automatically intercepts MVC controller actions annotated with [ProfileMethod].
/// Method-level attributes take precedence over class-level attributes.
/// </summary>
public sealed class ProfileMethodActionFilter : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // LastOrDefault ensures method-level [ProfileMethod] overrides controller-level [ProfileMethod]
        var profileAttr = context.ActionDescriptor.EndpointMetadata.OfType<ProfileMethodAttribute>().LastOrDefault();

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

/// <summary>
/// Minimal API Endpoint Filter enabling declarative profiling via <c>.WithRuntimeLensProfiling(...)</c>.
/// </summary>
public sealed class ProfileEndpointFilter : IEndpointFilter
{
    private readonly string _operationName;
    private readonly string _category;

    public ProfileEndpointFilter(string operationName, string category = "MinimalAPI")
    {
        _operationName = string.IsNullOrWhiteSpace(operationName) ? "Endpoint" : operationName;
        _category = string.IsNullOrWhiteSpace(category) ? "MinimalAPI" : category;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var engine = context.HttpContext.RequestServices.GetService<IRuntimeLens>();
        if (engine is null)
        {
            return await next(context).ConfigureAwait(false);
        }

        using var scope = engine.StartScope(_operationName, _category);
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            scope.TrackException(ex);
            throw;
        }
    }
}

public static class MinimalApiProfilingExtensions
{
    /// <summary>
    /// Attaches a RuntimeLens profiling span filter to a Minimal API endpoint.
    /// </summary>
    public static RouteHandlerBuilder WithRuntimeLensProfiling(this RouteHandlerBuilder builder, string operationName, string category = "MinimalAPI")
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        return builder.AddEndpointFilter(new ProfileEndpointFilter(operationName, category));
    }
}
