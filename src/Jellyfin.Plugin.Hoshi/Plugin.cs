using Jellyfin.Plugin.Hoshi.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Hoshi;

/// <summary>Hoshi, the communications officer for your media library.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "0ccaa91d-6593-4cd9-90fd-8e8f8ad29aeb";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Hoshi";

    public override Guid Id => Guid.Parse(PluginGuid);

    public override string Description =>
        "Adds dialogue-friendly stereo (2.0) and optional 2.1 audio tracks to surround-sound videos without ever discarding the original audio.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "Hoshi",
            DisplayName = "Hoshi",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "surround_sound",
        };
    }
}
