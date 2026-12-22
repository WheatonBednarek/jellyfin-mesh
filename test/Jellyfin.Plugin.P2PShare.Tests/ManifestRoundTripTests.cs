using System;
using System.Text.Json;
using Jellyfin.Plugin.P2PShare.Manifest;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Verifies that a manifest survives serialization exactly as the peer sends it.
/// </summary>
/// <remarks>
/// Metadata was arriving at the receiving instance and being stored empty. The peer emits
/// PascalCase JSON ("Overview", "ImageTags"), so the deserializer's casing rules are the thing
/// under test — this is precisely the boundary that silently drops fields.
/// </remarks>
public class ManifestRoundTripTests
{
    private static readonly JsonSerializerOptions PeerOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void FullMetadataSurvivesARoundTrip()
    {
        var original = new ManifestDocument
        {
            ServerId = "abc",
            GeneratedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Items =
            {
                new ManifestItem
                {
                    ItemId = "id1",
                    Name = "The Holdovers",
                    ProductionYear = 2023,
                    Overview = "A curmudgeonly instructor is forced to remain on campus.",
                    CommunityRating = 7.65f,
                    OfficialRating = "R",
                    PremiereDate = new DateTime(2023, 10, 27, 0, 0, 0, DateTimeKind.Utc),
                    Genres = { "Drama", "Comedy" },
                    Studios = { "Miramax" },
                    SizeBytes = 123,
                    Container = "mp4",
                    Bitrate = 1000,
                    ProviderIds = { ["Tmdb"] = "840430" },
                    ImageTags = { ["Primary"] = "tag123", ["Backdrop"] = "tag456" },
                    People = { new ManifestPerson { Name = "Paul Giamatti", Type = "Actor", Role = "Paul Hunham", SortOrder = 0 } }
                }
            }
        };

        // Emit exactly as Jellyfin's own serializer would (PascalCase, which is what the peer sent).
        var pascalJson = JsonSerializer.Serialize(original, new JsonSerializerOptions
        {
            PropertyNamingPolicy = null
        });

        var restored = JsonSerializer.Deserialize<ManifestDocument>(pascalJson, PeerOptions);

        Assert.NotNull(restored);
        var item = restored!.Items[0];

        Assert.Equal("The Holdovers", item.Name);
        Assert.Equal("A curmudgeonly instructor is forced to remain on campus.", item.Overview);
        Assert.Equal("R", item.OfficialRating);
        Assert.Equal(7.65f, item.CommunityRating);
        Assert.Equal(new DateTime(2023, 10, 27, 0, 0, 0, DateTimeKind.Utc), item.PremiereDate);
        Assert.Equal(new[] { "Drama", "Comedy" }, item.Genres);
        Assert.Equal(new[] { "Miramax" }, item.Studios);
        Assert.Equal("840430", item.ProviderIds["Tmdb"]);
        Assert.Equal("tag123", item.ImageTags["Primary"]);
        Assert.Equal("tag456", item.ImageTags["Backdrop"]);
        Assert.Single(item.People);
        Assert.Equal("Paul Giamatti", item.People[0].Name);
        Assert.Equal("Paul Hunham", item.People[0].Role);
    }

    [Fact]
    public void PascalCasePayloadBindsUnderBothOptionSets()
    {
        // Documents the boundary honestly. It was tempting to blame a case-sensitive read for
        // metadata arriving empty, but that is NOT the cause: with no naming policy applied,
        // "Overview" matches the property name exactly under either defaults set. Asserted here
        // so the real fix is not mis-attributed later.
        var original = new ManifestItem
        {
            Name = "Film",
            Overview = "A plot summary.",
            Genres = { "Drama" },
            ImageTags = { ["Primary"] = "tag" }
        };

        var pascalJson = JsonSerializer.Serialize(original, new JsonSerializerOptions
        {
            PropertyNamingPolicy = null
        });

        var withGeneral = JsonSerializer.Deserialize<ManifestItem>(pascalJson);
        Assert.Equal("A plot summary.", withGeneral!.Overview);
        Assert.Equal(new[] { "Drama" }, withGeneral.Genres);

        var withWeb = JsonSerializer.Deserialize<ManifestItem>(pascalJson, PeerOptions);
        Assert.Equal("A plot summary.", withWeb!.Overview);
        Assert.Equal(new[] { "Drama" }, withWeb.Genres);
    }

    [Fact]
    public void CamelCasePayloadAlsoBinds()
    {
        // Web defaults emit camelCase; a peer built from these DTOs may therefore send either
        // shape. Both must bind, which is why Web defaults are used on the read path.
        var original = new ManifestItem
        {
            Name = "Film",
            Overview = "A plot summary.",
            ImageTags = { ["Primary"] = "tag" }
        };

        var camelJson = JsonSerializer.Serialize(original, PeerOptions);
        var restored = JsonSerializer.Deserialize<ManifestItem>(camelJson, PeerOptions);

        Assert.Equal("A plot summary.", restored!.Overview);
        Assert.Equal("tag", restored.ImageTags["Primary"]);
    }

    [Fact]
    public void MissingMetadataDeserializesToEmptyNotThrows()
    {
        // An older peer, or one whose library has not been scraped, omits these fields entirely.
        const string minimal = """
            {"ServerId":"x","GeneratedAtUtc":"2026-01-01T00:00:00Z","Items":[
              {"ItemId":"i","Name":"Unknown Film","SizeBytes":10,"Container":"mkv","IdentitySignature":"sig"}
            ]}
            """;

        var document = JsonSerializer.Deserialize<ManifestDocument>(minimal, PeerOptions);

        Assert.NotNull(document);
        var item = document!.Items[0];

        Assert.Null(item.Overview);
        Assert.Empty(item.Genres);
        Assert.Empty(item.ImageTags);
        Assert.Empty(item.People);
        Assert.Equal("Unknown Film", item.Name);
    }
}
