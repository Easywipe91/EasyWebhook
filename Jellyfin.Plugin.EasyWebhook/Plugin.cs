using System.Globalization;
using Jellyfin.Plugin.EasyWebhook.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.EasyWebhook;

/// <summary>EasyWebhook – gruppierte Discord-Benachrichtigungen für neue Medien.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "EasyWebhook";

    public override Guid Id => Guid.Parse("36b3a8a0-8f02-42e9-aab4-005b710015f2");

    public override string Description =>
        "Schickt gruppierte Discord-Nachrichten: neue Serie, neue Staffel oder neue Folgen – ohne Spam bei großen Importen.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = string.Format(
                CultureInfo.InvariantCulture,
                "{0}.Configuration.configPage.html",
                GetType().Namespace)
        };
    }
}
