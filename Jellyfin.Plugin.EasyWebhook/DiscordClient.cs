using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.EasyWebhook.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EasyWebhook;

public sealed class DiscordMessage
{
    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    public int Color { get; set; }

    public string? PosterPath { get; set; }

    public List<(string Name, string Value, bool Inline)> Fields { get; } = new();
}

public sealed class DiscordClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DiscordClient> _log;

    public DiscordClient(IHttpClientFactory httpClientFactory, ILogger<DiscordClient> log)
    {
        _httpClientFactory = httpClientFactory;
        _log = log;
    }

    /// <summary>Sendet an Discord. Rückgabe: Erfolg + kurze Info für Log/Testknopf.</summary>
    public async Task<(bool Ok, string Info)> SendAsync(PluginConfiguration config, DiscordMessage message)
    {
        byte[]? posterBytes = null;
        string? posterName = null;
        string? posterMime = null;

        if (!string.IsNullOrEmpty(message.PosterPath) && File.Exists(message.PosterPath))
        {
            posterBytes = await File.ReadAllBytesAsync(message.PosterPath).ConfigureAwait(false);
            var ext = Path.GetExtension(message.PosterPath).ToLowerInvariant();
            (posterName, posterMime) = ext switch
            {
                ".png" => ("poster.png", "image/png"),
                ".webp" => ("poster.webp", "image/webp"),
                _ => ("poster.jpg", "image/jpeg")
            };
        }

        var embed = new
        {
            title = message.Title,
            description = message.Description,
            color = message.Color,
            thumbnail = posterName is null ? null : new { url = "attachment://" + posterName },
            fields = message.Fields.Count == 0
                ? null
                : message.Fields.Select(f => new { name = f.Name, value = f.Value, inline = f.Inline }).ToArray()
        };

        var payload = new
        {
            username = string.IsNullOrWhiteSpace(config.BotName) ? "Jellyfin" : config.BotName,
            embeds = new[] { embed }
        };

        var json = JsonSerializer.Serialize(payload, JsonOptions);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var content = new MultipartFormDataContent();
            content.Add(new StringContent(json, Encoding.UTF8, "application/json"), "payload_json");

            if (posterBytes is not null && posterName is not null && posterMime is not null)
            {
                var file = new ByteArrayContent(posterBytes);
                file.Headers.ContentType = new MediaTypeHeaderValue(posterMime);
                content.Add(file, "files[0]", posterName);
            }

            var client = _httpClientFactory.CreateClient();
            using var response = await client.PostAsync(config.WebhookUrl, content).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                _log.LogInformation("EasyWebhook: an Discord gesendet: {Title}", message.Title);
                return (true, "Gesendet");
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
                await Task.Delay(wait + TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                continue;
            }

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            _log.LogWarning("EasyWebhook: Discord antwortete {Status}: {Body}", (int)response.StatusCode, body);
            return (false, $"Discord antwortete {(int)response.StatusCode}: {body}");
        }

        return (false, "Discord: zu viele Anfragen, später erneut versuchen");
    }
}
