using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BgOptimizer.Services;

/// <summary>
/// Asks a language model running on this PC (Ollama or LM Studio's local server) to explain a program in plain words.
/// Only the fixed loopback addresses are used, so nothing leaves the PC. The answer is text to read, nothing more: it is
/// never parsed into an action, and every change still goes through the buttons and their confirmations. A program
/// listening on those ports could see what is asked (program names and paths) and answer anything, which is why the
/// window labels the answer as the model's opinion.
/// </summary>
internal static class LocalAdvisor
{
    private const string Ollama = "http://127.0.0.1:11434";
    private const string LmStudio = "http://127.0.0.1:1234";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(90),
        // Whatever listens on these ports is not trusted: a reply larger than this is refused instead of filling memory.
        MaxResponseContentBufferSize = 2 * 1024 * 1024,
    };

    public sealed record Answer(bool Ok, string Text, string? Model);

    public static async Task<Answer> AskAsync(string prompt, CancellationToken ct)
    {
        if (await FirstModel($"{Ollama}/api/tags", OllamaModels, ct) is { } om)
        {
            var body = new JsonObject { ["model"] = om, ["prompt"] = prompt, ["stream"] = false, ["options"] = new JsonObject { ["num_predict"] = 400 } };
            var text = await Post($"{Ollama}/api/generate", body, n => n?["response"]?.GetValue<string>(), ct);
            return text is null ? new(false, "", om) : new(true, Clean(text), om);
        }
        if (await FirstModel($"{LmStudio}/v1/models", OpenAiModels, ct) is { } lm)
        {
            var body = new JsonObject
            {
                ["model"] = lm, ["max_tokens"] = 400, ["temperature"] = 0.2,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            };
            var text = await Post($"{LmStudio}/v1/chat/completions", body, n => n?["choices"]?[0]?["message"]?["content"]?.GetValue<string>(), ct);
            return text is null ? new(false, "", lm) : new(true, Clean(text), lm);
        }
        return new(false, "", null);
    }

    internal static IEnumerable<string> OllamaModels(JsonNode? n) =>
        n?["models"]?.AsArray().Select(m => m?["name"]?.GetValue<string>()).OfType<string>() ?? [];

    internal static IEnumerable<string> OpenAiModels(JsonNode? n) =>
        n?["data"]?.AsArray().Select(m => m?["id"]?.GetValue<string>()).OfType<string>()
            .Where(id => !id.Contains("embed", StringComparison.OrdinalIgnoreCase)) ?? [];

    /// <summary>Reasoning models put their thinking between think tags; only the answer is shown, and it is kept short.</summary>
    internal static string Clean(string text)
    {
        var end = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (end >= 0) text = text[(end + 8)..];
        text = text.Trim();
        return text.Length > 3000 ? text[..3000] + "…" : text;
    }

    private static async Task<string?> FirstModel(string url, Func<JsonNode?, IEnumerable<string>> pick, CancellationToken ct)
    {
        try
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(2)); // nothing listening: answer at once instead of waiting
            var json = await Http.GetStringAsync(url, quick.Token);
            return pick(JsonNode.Parse(json)).FirstOrDefault();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
    }

    private static async Task<string?> Post(string url, JsonObject body, Func<JsonNode?, string?> read, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(url, content, ct);
            if (!response.IsSuccessStatusCode) return null;
            var text = await response.Content.ReadAsStringAsync(ct);
            return text.Length > 1_000_000 ? null : read(JsonNode.Parse(text));
        }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>What the model is told: the facts the window shows, and to answer in the user's language, briefly.</summary>
    internal static string Prompt(AgentTrace trace, SignatureInfo signature, string language)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"You help a non-expert decide what to do about a background program on their Windows laptop. Answer in the language with code '{language}', in at most 6 short lines:");
        sb.AppendLine("1) what this program most likely is and who makes it; 2) whether Windows or the laptop needs it; 3) which is best: Restrain (lower priority), Stop now, Keep it from starting, or leave it alone, and why. Say when you are not sure. Do not invent facts.");
        sb.AppendLine($"Program: {trace.Target.Name}; file: {trace.Target.ImagePath ?? "unknown"}; signature: {signature.Status} {signature.Signer}");
        foreach (var s in trace.Services) sb.AppendLine($"Service: {s.DisplayName} ({s.Name}), {s.State}, start {s.StartMode}, restarts after failure: {s.AutoRestart}, file: {s.ExePath}");
        foreach (var e in trace.Startup) sb.AppendLine($"Startup entry: {e.Name} ({e.Source}), enabled: {e.Enabled}, file: {e.TargetPath}");
        if (trace.Parents.Count > 0) sb.AppendLine("Started by: " + string.Join(" <- ", trace.Parents.Select(p => p.Name)));
        sb.AppendLine("Its running processes: " + string.Join(", ", trace.Family.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase)));
        return sb.ToString();
    }
}
