using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Primitives;

namespace ARI.API;

// A name (a model, a stage, a saved setup, an engine) is one file-name-like word, never a path, so it can never escape its folder.
public static class SafeNames
{
    public static bool IsSafe(string? name)
        => !string.IsNullOrWhiteSpace(name) && name != "." && name != ".."
           && name.IndexOfAny(['/', '\\', '\0']) < 0 && !name.Contains("..");

    private static readonly string[] namingQueryKeys = ["name", "modelName", "engine", "stageId", "stem", "file", "fileName"];

    public sealed class Filter : IActionFilter
    {
        public void OnActionExecuting(ActionExecutingContext context)
        {
            bool bad = context.RouteData.Values.Any(v => v.Value is string s && !IsSafe(s))
                    || namingQueryKeys.Any(k => context.HttpContext.Request.Query.TryGetValue(k, out StringValues values) && values.Any(v => !IsSafe(v)));
            if (bad)
                context.Result = new BadRequestObjectResult(new { error = "That name is not allowed." });
        }

        public void OnActionExecuted(ActionExecutedContext context) { }
    }
}
