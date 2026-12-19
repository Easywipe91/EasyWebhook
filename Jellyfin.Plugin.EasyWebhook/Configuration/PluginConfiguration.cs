using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.EasyWebhook.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Discord-Webhook-URL.</summary>
    public string WebhookUrl { get; set; } = string.Empty;

    /// <summary>Adresse des Jellyfin-Servers für Links/Knopf (leer = ohne Link).</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>Anzeigename des Absenders in Discord.</summary>
    public string BotName { get; set; } = "Jellyfin";

    /// <summary>Sekunden Ruhe, bevor gesammelte Neuzugänge gesendet werden.</summary>
    public int QuietSeconds { get; set; } = 120;

    /// <summary>Höchstdauer (Minuten), die auf Cover/Handlung neuer Titel gewartet wird. 0 = nicht warten.</summary>
    public int MaxWaitMinutes { get; set; } = 10;

    /// <summary>Auch neue Filme melden.</summary>
    public bool NotifyMovies { get; set; } = true;

    /// <summary>Maximale Länge der Handlung in der Nachricht.</summary>
    public int MaxOverviewLength { get; set; } = 350;
}
