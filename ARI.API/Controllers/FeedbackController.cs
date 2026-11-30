using Microsoft.AspNetCore.Http;
using ARI.API.Auth;
using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;

namespace ARI.API.Controllers;

// Snapshots are taken here rather than in the browser so they hold exactly what the model saw.
[Route("api/v1/feedback")]
[ApiController]
public class FeedbackController : ControllerBase
{
    private LLMModule? Llm => (LLMModule?)Modules.Llm;

    // The rated reply's prompt plus the two exchanges before it: enough to tell later why it read well or badly.
    private const int CONTEXT_PROMPTS = 3;

    // So a long tool-heavy run can't bloat one record.
    private const int CONTEXT_MAX_ITEMS = 12;

    /// ##########################
    ///     Chat UI
    /// ##########################
    // The vote is saved on click; the optional note usually follows a moment later via PATCH.
    [HttpPost]
    public IActionResult Rate([FromBody] RateRequest req)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (!UserSettings.Feedback.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Feedback is switched off in the control panel." });

        if (ParseVote(req.Vote) is not { } vote)
            return BadRequest("vote must be 'up' or 'down'.");

        if (string.IsNullOrWhiteSpace(req.ThreadKey) ||
            !Llm.Threads.TryGetValue(req.ThreadKey, out LLM.Thread? thread))
            return NotFound("No such thread.");
        if (!CanAccess(thread))
            return StatusCode(StatusCodes.Status403Forbidden);

        // The same filter the messages endpoint applies, so the client's index lines up.
        List<ThreadItem> visible = thread.History
            .Where(i => i.IsVisible && i is not Response { State: State.Cancelled })
            .ToList();

        int index = ResolveIndex(visible, req.MessageIndex, req.Timestamp);
        if (index < 0)
            return NotFound("That response is no longer in the thread.");
        if (visible[index] is not Response response)
            return BadRequest("That item is not a response.");

        // Prose only, no tool-card markup: what the model produced and what a finetune would train on.
        string text = response.ContextText ?? response.ContentText;
        if (string.IsNullOrWhiteSpace(text))
            return BadRequest("That response has no text to rate.");
        // Taken from the rendered reply, so it is kept as the user saw it.
        string? excerpt = string.IsNullOrWhiteSpace(req.Excerpt) ? null : System.Text.RegularExpressions.Regex.Replace(req.Excerpt.Trim(), @"\s+", " ");
        if (excerpt is { Length: > 2000 })
            return BadRequest("Select a shorter part to rate (2000 characters at most).");

        ResponseFeedback saved = FeedbackStore.Save(new ResponseFeedback
        {
            Id                = Guid.NewGuid().ToString("N"),
            Vote              = vote,
            Note              = (req.Note ?? "").Trim(),
            Excerpt           = excerpt,
            CreatedAt         = DateTime.Now,
            UpdatedAt         = DateTime.Now,
            ThreadKey         = thread.Key,
            ThreadTitle       = thread.Title,
            Pipeline          = thread.Pipeline.ToString().ToLowerInvariant(),
            ResponseTimestamp = response.Timestamp,
            Response          = text,
            Context           = BuildContext(visible, index),
        });

        return Ok(saved);
    }

    [HttpGet("enabled")]
    public IActionResult Enabled() => Ok(new { enabled = UserSettings.Feedback.Enabled });

    [HttpGet("~/api/v1/threads/{id}/feedback")]
    public IActionResult ForThread([FromRoute(Name = "id")] string threadKey) =>
        Llm is null ? StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.") :
        !Llm.Threads.TryGetValue(threadKey, out ARI.LLM.Thread? t) ? (Llm.GetPersistedInfo(threadKey) is { } saved && (User.IsAdmin() || saved.OwnerId == User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value) ? Ok(ForThreadList(threadKey)) : NotFound(new { error = "No such thread." })) :
        !CanAccess(t) ? StatusCode(StatusCodes.Status403Forbidden) :
        Ok(ForThreadList(threadKey));

    private static object ForThreadList(string threadKey) => FeedbackStore.ForThread(threadKey).Select(f => new
        {
            id                = f.Id,
            vote              = f.Vote,
            note              = f.Note,
            excerpt           = f.Excerpt,
            responseTimestamp = f.ResponseTimestamp,
        }).ToList();

    private bool CanAccess(LLM.Thread thread) =>
        User.IsAdmin()
        || thread.OwnerId == User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    private bool CanTouchRating(string id)
    {
        if (User.IsAdmin())
            return true;
        ResponseFeedback? f = FeedbackStore.Load().FirstOrDefault(x => x.Id == id);
        return f is not null && Llm is not null && Llm.Threads.TryGetValue(f.ThreadKey, out LLM.Thread? t) && CanAccess(t);
    }
    /// ##########################


    /// ##########################
    ///     Control panel
    /// ##########################
    [HttpGet("~/api/v1/admin/feedback")]
    public IActionResult List([FromQuery] string? vote)
    {
        List<ResponseFeedback> all = FeedbackStore.Load();

        // Totals of the whole set, not the filtered view.
        int up = all.Count(f => f.Vote == Vote.Up);
        int down = all.Count(f => f.Vote == Vote.Down);

        if (!string.IsNullOrWhiteSpace(vote))
            all = all.Where(f => f.Vote == ParseVote(vote)).ToList();

        return Ok(new
        {
            up,
            down,
            items = this.Page(all.OrderByDescending(f => f.CreatedAt).ToList()),
        });
    }

    [HttpPatch("{id}")]
    public IActionResult Edit(string id, [FromBody] EditRequest req)
    {
        Vote? vote = ParseVote(req.Vote);
        if (req.Vote is not null && vote is null)
            return BadRequest("vote must be 'up' or 'down'.");

        if (!CanTouchRating(id))
            return StatusCode(StatusCodes.Status403Forbidden);
        ResponseFeedback? updated = FeedbackStore.Update(id, vote, req.Note);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpDelete("{id}")]
    public IActionResult Delete(string id) =>
        !CanTouchRating(id) ? StatusCode(StatusCodes.Status403Forbidden) :
        FeedbackStore.Remove(id) ? Ok(new { ok = true }) : NotFound();

    // Ready to be reshaped into training pairs.
    [HttpGet("~/api/v1/admin/feedback/export")]
    public IActionResult Export()
    {
        string path = Path.Combine(Paths.Feedback, "responses.jsonl");
        byte[] bytes = System.IO.File.Exists(path)
            ? System.IO.File.ReadAllBytes(path)
            : Array.Empty<byte>();
        return File(bytes, "application/jsonl", $"ari-feedback-{DateTime.Now:yyyyMMdd-HHmm}.jsonl");
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    // The timestamp is the real identity: the index drifts whenever the thread grew between render and click.
    private static int ResolveIndex(List<ThreadItem> visible, int messageIndex, string? timestamp)
    {
        if (!string.IsNullOrWhiteSpace(timestamp) &&
            DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime ts))
        {
            int match = visible.FindIndex(i => i is Response && Math.Abs((i.Timestamp - ts).TotalMilliseconds) < 1);
            if (match >= 0)
                return match;
        }

        return messageIndex >= 0 && messageIndex < visible.Count ? messageIndex : -1;
    }

    private static List<FeedbackTurn> BuildContext(List<ThreadItem> visible, int index)
    {
        List<FeedbackTurn> turns = new();
        int prompts = 0;

        for (int i = index - 1; i >= 0 && turns.Count < CONTEXT_MAX_ITEMS; i--)
        {
            ThreadItem item = visible[i];
            string text = (item.ContextText ?? item.Message ?? "").Trim();
            if (text.Length == 0)
                continue;

            turns.Add(new FeedbackTurn(
                item is Prompt ? "user" : "ari",
                string.IsNullOrEmpty(item.AuthorName) ? (item is Prompt ? "User" : "ARI") : item.AuthorName,
                item.Timestamp,
                text));

            if (item is Prompt && ++prompts >= CONTEXT_PROMPTS)
                break;
        }

        turns.Reverse();
        return turns;
    }
    /// ##########################

    private static Vote? ParseVote(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "up" => Vote.Up,
        "down" => Vote.Down,
        _ => null,
    };
}

public record RateRequest(string ThreadKey, int MessageIndex, string? Timestamp, string? Vote, string? Note, string? Excerpt = null);
public record EditRequest(string? Vote, string? Note);
