using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using SmartReader;
using System.Text.RegularExpressions;

namespace ARI.LLM;

internal static class PageReader
{
    internal const int MIN_MEANINGFUL_CHARS = 200;

    internal static string Extract(string html, string sourceUrl)
    {
        Reader reader = new Reader(sourceUrl, html);
        Article article = reader.GetArticle();

        if (!article.IsReadable)
            return "";

        string body  = article.TextContent?.Trim() ?? "";
        string title = article.Title?.Trim() ?? "";

        if (body.Length == 0)
            return "";
        return title.Length > 0 ? $"Title: {title}\n\n{body}" : body;
    }

    // For a page that isn't an article: its main part without the menus. A wiki's menus alone can run to thousands of words,
    // and used to push the text itself past the limit.
    internal static string Plain(string html)
    {
        IDocument page = new HtmlParser().ParseDocument(html);
        foreach (IElement e in page.QuerySelectorAll("script,style,noscript,template,select,svg").ToList())
            e.Remove();
        string whole = Tidy(page.Body);
        IElement? main = page.QuerySelector("#mw-content-text,main,[role=main],article");
        foreach (IElement e in (main ?? page.Body)?.QuerySelectorAll("nav,aside,footer,[role=navigation]").ToList() ?? [])
            e.Remove();
        if (main is null)
            foreach (IElement e in page.QuerySelectorAll("header").ToList())
                e.Remove();
        string text = Tidy(main ?? page.Body);
        // Some pages put everything in those parts.
        return text.Length >= MIN_MEANINGFUL_CHARS ? text : whole;
    }

    // A space between elements, so words in neighbouring boxes don't run together.
    private static string Tidy(IElement? part)
        => part is null ? "" : Regex.Replace(string.Join(" ", part.GetDescendants().OfType<IText>().Select(t => t.Data)), @"\s+", " ").Trim();
}
