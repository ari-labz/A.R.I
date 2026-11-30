using Microsoft.AspNetCore.Mvc;

namespace ARI.API;

// With no limit or offset the whole list comes back, so existing callers are unaffected.
public static class Paging
{
    public const int MAX_LIMIT = 1000;

    public static List<T> Page<T>(this ControllerBase controller, IReadOnlyList<T> all)
    {
        controller.Response.Headers["X-Total-Count"] = all.Count.ToString();
        controller.Request.Query.TryGetValue("limit", out Microsoft.Extensions.Primitives.StringValues limitText);
        controller.Request.Query.TryGetValue("offset", out Microsoft.Extensions.Primitives.StringValues offsetText);
        int offset = int.TryParse(offsetText, out int o) && o > 0 ? o : 0;
        IEnumerable<T> slice = all.Skip(offset);
        if (int.TryParse(limitText, out int limit) && limit > 0)
            slice = slice.Take(Math.Min(limit, MAX_LIMIT));
        return slice.ToList();
    }
}
