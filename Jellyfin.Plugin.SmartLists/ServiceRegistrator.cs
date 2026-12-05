using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using MediaBrowser.Common;
using Jellyfin.Plugin.SmartLists.Services.Shared;
using Jellyfin.Plugin.SmartLists.Services;
using Jellyfin.Plugin.SmartLists.Services.Playlists;
using Jellyfin.Plugin.SmartLists.Services.Collections;

namespace Jellyfin.Plugin.SmartLists
{
    /// <summary>
    /// Service registrator for SmartLists plugin services.
    /// </summary>
    public sealed class ServiceRegistrator : IPluginServiceRegistrator
    {
        /// <summary>
        /// Registers services for the SmartLists plugin.
        /// </summary>
        /// <param name="serviceCollection">The service collection.</param>
        /// <param name="applicationHost">The application host.</param>
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            // Register RefreshStatusService first
            serviceCollection.AddSingleton<RefreshStatusService>();

            // Register image service for custom images
            serviceCollection.AddSingleton<SmartListImageService>();

            // Register file system and stores
            serviceCollection.AddSingleton<ISmartListFileSystem, SmartListFileSystem>();
            serviceCollection.AddSingleton<PlaylistStore>();
            serviceCollection.AddSingleton<CollectionStore>();

            // Register shuffle services (singletons: ShuffleService's per-(playlist, user)
            // locks are instance state, so every consumer must share one instance)
            serviceCollection.AddSingleton<ShuffleStateStore>();
            serviceCollection.AddSingleton<ShuffleService>();

            // Register the shuffle queue pusher (singleton: its per-session ledger is instance state)
            serviceCollection.AddSingleton<ShuffleQueuePusher>(sp =>
            {
                var libraryManager = sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>();
                return new ShuffleQueuePusher(
                    new SessionPlayCommandSender(sp.GetRequiredService<MediaBrowser.Controller.Session.ISessionManager>()),
                    itemId => libraryManager.GetItemById(itemId) is MediaBrowser.Controller.Entities.TV.Episode,
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ShuffleQueuePusher>>());
            });

            // Register playlist and collection services
            serviceCollection.AddSingleton<PlaylistService>();
            serviceCollection.AddSingleton<CollectionService>();

            // Register backup service
            serviceCollection.AddSingleton<IBackupService, BackupService>();

            // Register scheduled tasks
            serviceCollection.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, CleanupTask>();
            serviceCollection.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, BackupTask>();

            // Register RefreshQueueService as singleton
            serviceCollection.AddSingleton<RefreshQueueService>(sp =>
            {
                var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RefreshQueueService>>();
                var userManager = sp.GetRequiredService<MediaBrowser.Controller.Library.IUserManager>();
                var libraryManager = sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>();
                var playlistManager = sp.GetRequiredService<MediaBrowser.Controller.Playlists.IPlaylistManager>();
                var collectionManager = sp.GetRequiredService<MediaBrowser.Controller.Collections.ICollectionManager>();
                var userDataManager = sp.GetRequiredService<MediaBrowser.Controller.Library.IUserDataManager>();
                var providerManager = sp.GetRequiredService<MediaBrowser.Controller.Providers.IProviderManager>();
                var applicationPaths = sp.GetRequiredService<MediaBrowser.Controller.IServerApplicationPaths>();
                var refreshStatusService = sp.GetRequiredService<RefreshStatusService>();
                var loggerFactory = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();
                var imageService = sp.GetRequiredService<SmartListImageService>();
                var shuffleService = sp.GetRequiredService<ShuffleService>();

                var queueService = new RefreshQueueService(
                    logger,
                    userManager,
                    libraryManager,
                    playlistManager,
                    collectionManager,
                    userDataManager,
                    providerManager,
                    applicationPaths,
                    refreshStatusService,
                    loggerFactory,
                    shuffleService,
                    imageService);

                // Set the reference in RefreshStatusService
                refreshStatusService.SetRefreshQueueService(queueService);

                return queueService;
            });
            
            // Register storage migration service BEFORE auto-refresh to ensure storage is migrated first
            serviceCollection.AddHostedService<StorageMigrationHostedService>();

            serviceCollection.AddHostedService<AutoRefreshHostedService>();
            serviceCollection.AddHostedService<ShufflePlaybackHostedService>();
            serviceCollection.AddScoped<IManualRefreshService, ManualRefreshService>();

            // Register Plugin Pages integration as a hosted service
            serviceCollection.AddHostedService<PluginPagesRegistrationService>();
        }
    }
}

