using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.SmartLists.Core.Enums;
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Services.Shared;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

/// <summary>
/// Guards the polymorphic wire contract of <see cref="SmartListDto"/>.
///
/// Jellyfin's MVC output formatter serializes without a naming policy (PascalCase)
/// and registers a string enum converter. Under .NET 10 System.Text.Json a
/// polymorphic type may not expose a serialized property with the same name as its
/// type discriminator ("Type"), so the list endpoints used by the configuration UI
/// must keep exactly one "Type" member carrying the discriminator value.
/// </summary>
public class SmartListDtoSerializationTests
{
    private static JsonSerializerOptions CreateJellyfinLikeOptions() => new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void SerializeAsBaseType_JellyfinLikeOptions_DoesNotThrow()
    {
        SmartListDto[] lists =
        [
            new SmartPlaylistDto { Name = "Playlist one" },
            new SmartCollectionDto { Name = "Collection one" }
        ];

        var exception = Record.Exception(() => JsonSerializer.Serialize(lists, CreateJellyfinLikeOptions()));

        Assert.Null(exception);
    }

    [Fact]
    public void SerializeAsBaseType_JellyfinLikeOptions_WritesTypeDiscriminator()
    {
        SmartListDto[] lists =
        [
            new SmartPlaylistDto { Name = "Playlist one" },
            new SmartCollectionDto { Name = "Collection one" }
        ];

        var json = JsonSerializer.Serialize(lists, CreateJellyfinLikeOptions());

        Assert.Contains("\"Type\":\"Playlist\"", json);
        Assert.Contains("\"Type\":\"Collection\"", json);
    }

    [Fact]
    public void SerializeAsDerivedType_JellyfinLikeOptions_StillRoundTripsClrType()
    {
        var playlist = new SmartPlaylistDto { Name = "Playlist one" };

        var json = JsonSerializer.Serialize(playlist, CreateJellyfinLikeOptions());
        var roundTripped = JsonSerializer.Deserialize<SmartPlaylistDto>(json, CreateJellyfinLikeOptions());

        Assert.NotNull(roundTripped);
        Assert.Equal(SmartListType.Playlist, roundTripped.Type);
    }

    [Fact]
    public void DeserializeRequestBody_SentByUi_SelectsDerivedTypeAndSetsClrType()
    {
        // System.Text.Json requires the type discriminator to be the first member of the
        // object; the configuration UI preserves that order because responses emit it first,
        // and config-bulk-actions.js rebuilds bodies as { Type: targetType, ...rest }.
        const string Body = """
            {"Type":"Collection","Name":"Restored list","Public":false}
            """;

        var dto = JsonSerializer.Deserialize<SmartListDto>(Body, CreateJellyfinLikeOptions());

        Assert.IsType<SmartCollectionDto>(dto);
        Assert.Equal(SmartListType.Collection, dto!.Type);
    }

    [Fact]
    public void SerializeAsBaseType_WritesDiscriminatorBeforeOtherMembers()
    {
        var json = JsonSerializer.Serialize<SmartListDto>(
            new SmartPlaylistDto { Name = "Playlist one" },
            CreateJellyfinLikeOptions());

        Assert.StartsWith("""{"Type":"Playlist",""", json);
    }

    [Fact]
    public void PlaylistSerialization_WritesShuffleAutoContinue()
    {
        var dto = new SmartPlaylistDto { Name = "x", ShuffleMode = ShuffleMode.RoundBased, ShuffleAutoContinue = false };

        var json = JsonSerializer.Serialize(dto, CreateJellyfinLikeOptions());

        Assert.Contains("\"ShuffleAutoContinue\":false", json);
    }

    [Fact]
    public void PlaylistSerialization_MissingShuffleAutoContinue_DefaultsToTrue()
    {
        // Lists saved before the flag existed must load as enabled.
        const string Legacy = """
            {"Type":"Playlist","Name":"old","ShuffleMode":"RoundBased"}
            """;

        var dto = JsonSerializer.Deserialize<SmartPlaylistDto>(Legacy, CreateJellyfinLikeOptions());

        Assert.NotNull(dto);
        Assert.True(dto.ShuffleAutoContinue);
    }

    [Fact]
    public void DeserializeStoredFile_WithLegacyTypeMember_StillWorks()
    {
        // Store files written by earlier versions contain a "Type" member. Stores always
        // deserialize into the concrete DTO, whose constructor sets Type, so that member is
        // simply ignored now that the discriminator is the only wire representation.
        const string StoredFile = """
            {"Type":"Playlist","Name":"Stored list","Public":true,"ShuffleMode":"RoundBased"}
            """;

        var dto = JsonSerializer.Deserialize<SmartPlaylistDto>(StoredFile, SmartListFileSystem.SharedJsonOptions);

        Assert.NotNull(dto);
        Assert.Equal(SmartListType.Playlist, dto.Type);
        Assert.Equal(ShuffleMode.RoundBased, dto.ShuffleMode);
        Assert.True(dto.Public);
    }
}
