using System.Text.RegularExpressions;
using BazaarGameShared.Domain.Cards;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.Runtime;

/// <summary>
/// Resolves the live zh-CN title for cards and embeds the user's locally
/// extracted card thumbnails. Analysis output should be readable without
/// knowing the game's English internal identifiers.
/// </summary>
public sealed class DisplayCatalog
{
    private readonly Dictionary<Guid, string> _names = new();
    private readonly Dictionary<string, string> _art =
        new(StringComparer.OrdinalIgnoreCase);

    private DisplayCatalog() { }

    public static DisplayCatalog Load(CardRepository repo, string? artDirectory = null)
    {
        var catalog = new DisplayCatalog();
        catalog.LoadNames(repo);
        catalog.LoadArt(artDirectory ?? FindArtDirectory());
        return catalog;
    }

    public string Name(Guid id, string fallback)
        => _names.GetValueOrDefault(id, fallback);

    public string Name(TCardBase card)
        => Name(card.Id, card.InternalName);

    public string? ArtDataUri(string internalName)
    {
        foreach (var key in ArtKeys(internalName))
            if (_art.TryGetValue(key, out var path) && File.Exists(path))
                return "data:image/webp;base64," + Convert.ToBase64String(File.ReadAllBytes(path));
        return null;
    }

    private void LoadNames(CardRepository repo)
    {
        var translationsPath = Path.Combine(
            Path.GetDirectoryName(repo.SourcePath) ?? string.Empty,
            "translations", "zh-CN.bytes");
        if (!File.Exists(translationsPath)) return;

        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = translationsPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        using (var connection = new SqliteConnection(builder.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT hash, text FROM translation";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                translations[reader.GetString(0)] = reader.GetString(1);
        }

        foreach (var card in repo.Items.Values.Cast<TCardBase>().Concat(repo.Skills.Values))
        {
            var key = card.Localization.Title.Key;
            if (!string.IsNullOrEmpty(key)
                && translations.TryGetValue(key, out var translated)
                && !string.IsNullOrWhiteSpace(translated))
                _names[card.Id] = translated;
        }
    }

    private void LoadArt(string? artDirectory)
    {
        if (string.IsNullOrWhiteSpace(artDirectory)) return;
        var indexPath = Path.Combine(artDirectory, "index.json");
        if (!File.Exists(indexPath)) return;
        var root = JObject.Parse(File.ReadAllText(indexPath));
        foreach (var property in (root["cards"] as JObject)?.Properties()
                                 ?? Enumerable.Empty<JProperty>())
        {
            var relative = (string?)property.Value["file"];
            if (!string.IsNullOrWhiteSpace(relative))
                _art[property.Name] = Path.GetFullPath(Path.Combine(artDirectory, relative));
        }
    }

    private static IEnumerable<string> ArtKeys(string name)
    {
        var key = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", string.Empty);
        yield return key;
        // Two shipped texture families preserve old misspellings.
        if (key.Contains("dooltron", StringComparison.Ordinal))
            yield return key.Replace("dooltron", "dootron", StringComparison.Ordinal);
        if (key.Contains("jabalian", StringComparison.Ordinal))
            yield return key.Replace("jabalian", "jaballian", StringComparison.Ordinal);
    }

    private static string? FindArtDirectory()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            for (var up = 0; up < 9 && directory is not null; up++, directory = directory.Parent)
            {
                var direct = Path.Combine(directory.FullName, "art", "index.json");
                if (File.Exists(direct)) return Path.GetDirectoryName(direct);
                var repository = Path.Combine(directory.FullName, "current_bazaar_research",
                    "sandbox", "art", "index.json");
                if (File.Exists(repository)) return Path.GetDirectoryName(repository);
            }
        }
        return null;
    }
}
