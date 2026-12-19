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
    /// <summary>Kleine Zeile über dem Titel (wie „… ist live!“ beim Twitch-Bot).</summary>
    public string? Author { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Url { get; set; }

    public string? Description { get; set; }

    public int Color { get; set; }

    /// <summary>Cover rechts oben (Thumbnail).</summary>
    public string? PosterPath { get; set; }

    /// <summary>Großes Bild unten (Hintergrundbild der Serie/des Films).</summary>
    public string? BackdropPath { get; set; }

    public string? Footer { get; set; }

    public DateTime? Timestamp { get; set; }

    public string? ButtonLabel { get; set; }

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
        var poster = await LoadImage(message.PosterPath, "poster").ConfigureAwait(false);
        var backdrop = await LoadImage(message.BackdropPath, "backdrop").ConfigureAwait(false);
        var files = new[] { poster, backdrop }.Where(f => f is not null).Select(f => f!.Value).ToList();

        var embed = new
        {
            author = string.IsNullOrWhiteSpace(message.Author) ? null : new { name = message.Author },
            title = Cut(message.Title, 256),
            url = message.Url,
            description = Cut(message.Description, 4000),
            color = message.Color,
            thumbnail = poster is null ? null : new { url = "attachment://" + poster.Value.Name },
            image = backdrop is null ? null : new { url = "attachment://" + backdrop.Value.Name },
            fields = message.Fields.Count == 0
                ? null
                : message.Fields.Take(25).Select(f => new { name = Cut(f.Name, 256), value = Cut(f.Value, 1024), inline = f.Inline }).ToArray(),
            footer = string.IsNullOrWhiteSpace(message.Footer) ? null : new { text = message.Footer },
            timestamp = message.Timestamp?.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
        };

        // Link-Knopf wie beim Twitch-Bot („Stream ansehen“) – nur mit eingetragener Jellyfin-Adresse
        object[]? components = string.IsNullOrWhiteSpace(message.Url) || string.IsNullOrWhiteSpace(message.ButtonLabel)
            ? null
            : new object[] { new { type = 1, components = new object[] { new { type = 2, style = 5, label = message.ButtonLabel, url = message.Url } } } };

        var withButton = await Post(config, embed, components, files).ConfigureAwait(false);
        if (withButton.Ok || components is null || withButton.Status != 400)
        {
            return (withButton.Ok, withButton.Info);
        }

        // Discord lehnt den Knopf ab (ältere Webhooks) -> ohne Knopf noch einmal
        var plain = await Post(config, embed, null, files).ConfigureAwait(false);
        return (plain.Ok, plain.Info);
    }

    private static string? Cut(string? text, int max) =>
        text is null ? null : (text.Length <= max ? text : text[..(max - 1)] + "…");

    private static async Task<(string Name, string Mime, byte[] Data)?> LoadImage(string? path, string baseName)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || new FileInfo(path).Length > 8 * 1024 * 1024)
        {
            return null;
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        var (fileExt, mime) = ext switch
        {
            ".png" => (".png", "image/png"),
            ".webp" => (".webp", "image/webp"),
            _ => (".jpg", "image/jpeg")
        };
        return (baseName + fileExt, mime, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
    }

    private async Task<(bool Ok, int Status, string Info)> Post(
        PluginConfiguration config, object embed, object[]? components, List<(string Name, string Mime, byte[] Data)> files)
    {
        var payload = new
        {
            username = string.IsNullOrWhiteSpace(config.BotName) ? "Jellyfin" : config.BotName,
            embeds = new[] { embed },
            components
        };

        var json = JsonSerializer.Serialize(payload, JsonOptions);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var content = new MultipartFormDataContent();
            content.Add(new StringContent(json, Encoding.UTF8, "application/json"), "payload_json");

            for (var i = 0; i < files.Count; i++)
            {
                var file = new ByteArrayContent(files[i].Data);
                file.Headers.ContentType = new MediaTypeHeaderValue(files[i].Mime);
                content.Add(file, $"files[{i}]", files[i].Name);
            }

            var url = config.WebhookUrl;
            if (components is not null)
            {
                url += (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "with_components=true";
            }

            var client = _httpClientFactory.CreateClient();
            using var response = await client.PostAsync(url, content).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                _log.LogInformation("EasyWebhook: an Discord gesendet");
                return (true, 200, "Gesendet");
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
                await Task.Delay(wait + TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                continue;
            }

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            _log.LogWarning("EasyWebhook: Discord antwortete {Status}: {Body}", (int)response.StatusCode, body);
            return (false, (int)response.StatusCode, $"Discord antwortete {(int)response.StatusCode}: {body}");
        }

        return (false, 429, "Discord: zu viele Anfragen, später erneut versuchen");
    }
}
