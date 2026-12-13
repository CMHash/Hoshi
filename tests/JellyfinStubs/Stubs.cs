#nullable disable
#pragma warning disable
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;

namespace MediaBrowser.Model.Plugins
{
    public class BasePluginConfiguration { }
    public interface IHasWebPages { IEnumerable<PluginPageInfo> GetPages(); }
    public class PluginPageInfo
    {
        public string Name { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public string EmbeddedResourcePath { get; set; } = string.Empty;
        public bool EnableInMainMenu { get; set; }
        public string? MenuSection { get; set; }
        public string? MenuIcon { get; set; }
    }
}
namespace MediaBrowser.Model.Serialization { public interface IXmlSerializer { } }
namespace MediaBrowser.Common.Configuration
{
    public interface IApplicationPaths { string ProgramDataPath { get; } string DataPath { get; } string PluginConfigurationsPath { get; } string CachePath { get; } string TempDirectory { get; } }
}
namespace MediaBrowser.Common.Plugins
{
    public abstract class BasePlugin<TConfigurationType> where TConfigurationType : MediaBrowser.Model.Plugins.BasePluginConfiguration
    {
        protected BasePlugin(MediaBrowser.Common.Configuration.IApplicationPaths applicationPaths, MediaBrowser.Model.Serialization.IXmlSerializer xmlSerializer) { }
        public abstract string Name { get; }
        public virtual string Description => string.Empty;
        public virtual System.Guid Id { get; private set; }
        public string DataFolderPath { get; private set; }
        public TConfigurationType Configuration { get; protected set; }
    }
}
namespace MediaBrowser.Common.Api { public static class Policies { public const string RequiresElevation = "RequiresElevation"; } }
namespace MediaBrowser.Controller { public interface IServerApplicationHost { } }
namespace MediaBrowser.Controller.Plugins
{
    public interface IPluginServiceRegistrator { void RegisterServices(IServiceCollection serviceCollection, MediaBrowser.Controller.IServerApplicationHost applicationHost); }
}
namespace MediaBrowser.Controller.MediaEncoding { public interface IMediaEncoder { string EncoderPath { get; } string ProbePath { get; } } }
namespace MediaBrowser.Model.Entities
{
    public enum CollectionTypeOptions { movies = 0, tvshows = 1, music = 2, musicvideos = 3, homevideos = 4, boxsets = 5, books = 6, mixed = 7 }
    public class VirtualFolderInfo
    {
        public string Name { get; set; }
        public string[] Locations { get; set; } = System.Array.Empty<string>();
        public CollectionTypeOptions? CollectionType { get; set; }
        public string ItemId { get; set; }
    }
}
namespace Jellyfin.Data.Enums { public enum BaseItemKind { Episode, Movie, MusicVideo, Video } }
namespace MediaBrowser.Controller.Entities
{
    public class BaseItem { public virtual string Name { get; set; } public virtual string Path { get; set; } public int? ProductionYear { get; set; } }
    public class InternalItemsQuery
    {
        public int? Limit { get; set; }
        public bool Recursive { get; set; }
        public Jellyfin.Data.Enums.BaseItemKind[] IncludeItemTypes { get; set; }
        public string? SearchTerm { get; set; }
    }
}
namespace MediaBrowser.Controller.Library
{
    public interface ILibraryManager
    {
        List<MediaBrowser.Model.Entities.VirtualFolderInfo> GetVirtualFolders();
        void QueueLibraryScan();
        IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> GetItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query);
    }
}
namespace MediaBrowser.Model.Tasks
{
    public enum TaskTriggerInfoType { DailyTrigger, WeeklyTrigger, IntervalTrigger, StartupTrigger }
    public class TaskTriggerInfo { public TaskTriggerInfoType Type { get; set; } public long? TimeOfDayTicks { get; set; } public long? IntervalTicks { get; set; } public System.DayOfWeek? DayOfWeek { get; set; } public long? MaxRuntimeTicks { get; set; } }
    public interface IScheduledTask
    {
        string Name { get; } string Key { get; } string Description { get; } string Category { get; }
        System.Threading.Tasks.Task ExecuteAsync(System.IProgress<double> progress, System.Threading.CancellationToken cancellationToken);
        IEnumerable<TaskTriggerInfo> GetDefaultTriggers();
    }
}
