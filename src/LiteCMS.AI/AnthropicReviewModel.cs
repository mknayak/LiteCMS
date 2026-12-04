using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Services.Review;

namespace LiteCMS.AI;

public sealed class AnthropicOptions
{
    /// <summary>Organisation key used only for agent review (never a user's Studio key).</summary>
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "claude-sonnet-5-5";
    /// <summary>Model for small judgement jobs (brand and terminology). Empty: use <see cref="Model"/> for everything.</summary>
    public string SmallModel { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.anthropic.com";
    public int MaxTokens { get; set; } = 2000;
    /// <summary>Retries on rate limits and overload (429, 529, 5xx).</summary>
    public int MaxRetries { get; set; } = 2;
}

/// <summary>
/// Scores agent review dimensions with the Anthropic Messages API. Any failure becomes <see cref="ReviewModelUnavailableException"/>,
/// which LiteCMS treats as "a person must check this": it never auto-approves on an error.
/// </summary>
public sealed class AnthropicReviewModel(HttpClient http, AnthropicOptions options) : IReviewModel
{
    public string Name => $"anthropic:{options.Model}";

    public async Task<ReviewModelResult> ScoreAsync(ReviewModelRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey)) throw new ReviewModelUnavailableException("no review API key is configured");
        var model = request.Tier == ModelTier.Small && !string.IsNullOrWhiteSpace(options.SmallModel) ? options.SmallModel : options.Model;
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = options.MaxTokens,
            // No temperature: current models reject it ("deprecated for this model"). Consistency comes from the fixed
            // prompts, the strict JSON reply and version-bound results instead.
            // The system prompt holds the stable part (instructions and active rules), so the provider caches it across reviews.
            ["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.System, ["cache_control"] = new JsonObject { ["type"] = "ephemeral" } }),
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = request.Prompt }),
        }.ToJsonString();

        for (var attempt = 0; ; attempt++)
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, options.BaseUrl.TrimEnd('/') + "/v1/messages")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            msg.Headers.Add("x-api-key", options.ApiKey);
            msg.Headers.Add("anthropic-version", "2023-06-01");
            msg.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            HttpResponseMessage res;
            try { res = await http.SendAsync(msg, ct); }
            catch (HttpRequestException ex) { throw new ReviewModelUnavailableException("couldn't reach the AI provider: " + ex.Message, ex); }
            using (res)
            {
                var text = await res.Content.ReadAsStringAsync(ct);
                if (res.IsSuccessStatusCode) return ReviewModelReply.Parse(Extract(text)) with { Usage = Usage(text), Model = "anthropic:" + model };
                var retryable = res.StatusCode is HttpStatusCode.TooManyRequests or (HttpStatusCode)529 || (int)res.StatusCode >= 500;
                if (retryable && attempt < options.MaxRetries)
                {
                    var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * (attempt + 1));
                    await Task.Delay(wait > TimeSpan.FromSeconds(20) ? TimeSpan.FromSeconds(20) : wait, ct);
                    continue;
                }
                throw new ReviewModelUnavailableException(res.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "the review API key was rejected",
                    HttpStatusCode.TooManyRequests or (HttpStatusCode)529 => "the AI provider is overloaded or rate-limited",
                    _ => $"the AI provider answered {(int)res.StatusCode}: {ErrorMessage(text)}",
                });
            }
        }
    }

    private static string Extract(string responseJson)
    {
        try
        {
            var root = JsonNode.Parse(responseJson) as JsonObject;
            if (root?["stop_reason"]?.ToString() == "max_tokens") throw new ReviewModelUnavailableException("the scorer's reply was cut off");
            var parts = (root?["content"] as JsonArray)?.OfType<JsonObject>().Where(c => c["type"]?.ToString() == "text").Select(c => c["text"]?.ToString());
            var text = string.Join("\n", parts ?? []);
            if (string.IsNullOrWhiteSpace(text)) throw new ReviewModelUnavailableException("the scorer returned no text");
            return text;
        }
        catch (JsonException ex) { throw new ReviewModelUnavailableException("the AI provider's reply was not JSON", ex); }
    }

    private static ReviewUsage? Usage(string responseJson)
    {
        try
        {
            var u = JsonNode.Parse(responseJson)?["usage"];
            if (u is null) return null;
            static int I(JsonNode? n) => int.TryParse(n?.ToString(), out var i) ? i : 0;
            return new ReviewUsage(I(u["input_tokens"]), I(u["output_tokens"]), I(u["cache_read_input_tokens"]), I(u["cache_creation_input_tokens"]));
        }
        catch { return null; }
    }

    private static string ErrorMessage(string body)
    {
        try { return (JsonNode.Parse(body)?["error"]?["message"]?.ToString() ?? body)[..Math.Min(200, body.Length)]; }
        catch { return body.Length > 200 ? body[..200] : body; }
    }
}
