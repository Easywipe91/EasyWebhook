using Jellyfin.Plugin.EasyWebhook.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EasyWebhook;

/// <summary>Knopf „Testnachricht senden“ in den Plugin-Einstellungen.</summary>
[ApiController]
[Route("EasyWebhook")]
[Authorize(Policy = "RequiresElevation")]
public class TestController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;

    public TestController(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
    }

    [HttpPost("Test")]
    [Produces("application/json")]
    public async Task<ActionResult<object>> SendTest()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (string.IsNullOrWhiteSpace(config.WebhookUrl))
        {
            return new { ok = false, message = "Keine Webhook-URL gespeichert. Bitte erst eintragen und speichern." };
        }

        var client = new DiscordClient(_httpClientFactory, _loggerFactory.CreateLogger<DiscordClient>());
        var message = new DiscordMessage
        {
            Title = "EasyWebhook: Testnachricht",
            Description = "Wenn du das liest, funktioniert die Verbindung zu Discord.",
            Color = 0x7C5CFF
        };

        try
        {
            var (ok, info) = await client.SendAsync(config, message).ConfigureAwait(false);
            return new { ok, message = ok ? "Testnachricht gesendet – schau in Discord nach." : info };
        }
        catch (Exception ex)
        {
            return new { ok = false, message = "Fehler: " + ex.Message };
        }
    }
}
