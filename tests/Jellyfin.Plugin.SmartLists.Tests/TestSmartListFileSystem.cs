using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Services.Shared;

namespace Jellyfin.Plugin.SmartLists.Tests;

internal sealed class TestSmartListFileSystem(string basePath) : ISmartListFileSystem
{
    public string BasePath { get; } = basePath;

    public string GetSmartListFolderPath(string smartListId) => Path.Combine(BasePath, smartListId);
    public string GetSmartListConfigPath(string smartListId) => Path.Combine(GetSmartListFolderPath(smartListId), "config.json");
    public string? GetSmartListFilePath(string smartListId) => null;
    public string[] GetAllSmartListFilePaths() => Array.Empty<string>();
    public string GetSmartListPath(string fileName) => Path.Combine(BasePath, fileName + ".json");
    public string GetLegacyPath(string fileName) => Path.Combine(BasePath, "legacy", fileName + ".json");

    public Task<(SmartPlaylistDto[] Playlists, SmartCollectionDto[] Collections)> GetAllSmartListsAsync()
        => Task.FromResult((Array.Empty<SmartPlaylistDto>(), Array.Empty<SmartCollectionDto>()));

    public string GetShuffleFolderPath(string smartListId) => Path.Combine(GetSmartListFolderPath(smartListId), "shuffle");
    public string GetShuffleStatePath(string smartListId, Guid userId) => Path.Combine(GetShuffleFolderPath(smartListId), userId.ToString("N") + ".json");
}