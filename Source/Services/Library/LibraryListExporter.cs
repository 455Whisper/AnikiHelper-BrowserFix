using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AnikiHelper.Services.Library
{
    /// <summary>
    /// Writes a plain-text list of every game in the library with its platform(s), and a
    /// section listing duplicates (same name once ™/®, case and punctuation are ignored), with
    /// where each copy comes from so they can be told apart.
    /// </summary>
    public static class LibraryListExporter
    {
        public static string Export(IPlayniteAPI api)
        {
            var games = api.Database.Games.ToList();

            Func<Game, string> platformsOf = g =>
            {
                var names = g.Platforms?.Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name))
                    .Select(p => p.Name.Trim()).Distinct().ToList();
                return names != null && names.Count > 0 ? string.Join(", ", names) : "No platform";
            };
            Func<Game, string> sourceOf = g =>
            {
                if (g.Source != null && !string.IsNullOrWhiteSpace(g.Source.Name))
                {
                    return g.Source.Name.Trim();
                }

                var library = g.PluginId == Guid.Empty ? null :
                    api.Addons.Plugins.OfType<LibraryPlugin>().FirstOrDefault(p => p.Id == g.PluginId);
                return library != null && !string.IsNullOrWhiteSpace(library.Name) ? library.Name : "Added manually";
            };
            Func<Game, string> nameOf = g => string.IsNullOrWhiteSpace(g.Name) ? "(no name)" : g.Name.Trim();

            var sorted = games.OrderBy(g => nameOf(g), StringComparer.CurrentCultureIgnoreCase)
                              .ThenBy(g => platformsOf(g), StringComparer.CurrentCultureIgnoreCase)
                              .ToList();

            var duplicates = sorted.GroupBy(g => Normalize(nameOf(g)))
                                   .Where(group => group.Key.Length > 0 && group.Count() > 1)
                                   .OrderBy(group => nameOf(group.First()), StringComparer.CurrentCultureIgnoreCase)
                                   .ToList();

            var text = new StringBuilder();
            text.AppendLine("PLAYNITE LIBRARY");
            text.AppendLine("Exported " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            text.AppendLine(games.Count + " games  •  " + duplicates.Count + " names appear more than once");
            text.AppendLine();

            text.AppendLine("ALL GAMES  (name — platform)");
            text.AppendLine(new string('=', 60));
            foreach (var game in sorted)
            {
                text.AppendLine(nameOf(game) + " — " + platformsOf(game) + (game.Hidden ? "  [hidden]" : string.Empty));
            }

            text.AppendLine();
            text.AppendLine("DUPLICATES  (" + duplicates.Count + ")");
            text.AppendLine(new string('=', 60));
            if (duplicates.Count == 0)
            {
                text.AppendLine("None found.");
            }

            foreach (var group in duplicates)
            {
                text.AppendLine(nameOf(group.First()) + "  ×" + group.Count());
                foreach (var game in group)
                {
                    text.AppendLine("    - " + nameOf(game) + " — " + platformsOf(game) + " — " + sourceOf(game) +
                                    (game.IsInstalled ? " — installed" : string.Empty) +
                                    (game.Hidden ? " — hidden" : string.Empty));
                }

                text.AppendLine();
            }

            var folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }

            var stamp = DateTime.Now.ToString("yyyy-MM-dd HHmm");
            var path = Path.Combine(folder, "Playnite Library " + stamp + ".txt");
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(true));

            // Same list as data (with each game's id and current features) for a round trip:
            // upload it to Claude, get back a CSV of features, apply it with "Import game features".
            var featureNames = api.Database.Features.ToDictionary(f => f.Id, f => f.Name);
            var csv = new StringBuilder();
            csv.AppendLine("Id,Name,Platform,Source,Features,Hidden,Installed");
            foreach (var game in sorted)
            {
                var has = game.FeatureIds == null ? string.Empty : string.Join(";", game.FeatureIds
                    .Where(featureNames.ContainsKey).Select(fid => featureNames[fid]));
                csv.AppendLine(string.Join(",", new[]
                {
                    game.Id.ToString(),
                    GameFeatureImporter.Csv(nameOf(game)),
                    GameFeatureImporter.Csv(platformsOf(game)),
                    GameFeatureImporter.Csv(sourceOf(game)),
                    GameFeatureImporter.Csv(has),
                    game.Hidden ? "yes" : "no",
                    game.IsInstalled ? "yes" : "no"
                }));
            }

            File.WriteAllText(Path.ChangeExtension(path, ".csv"), csv.ToString(), new UTF8Encoding(true));
            return path;
        }

        /// <summary>"Halo: The Master Chief Collection™" and "HALO The Master Chief Collection" match.</summary>
        private static string Normalize(string name)
        {
            var s = (name ?? string.Empty).ToLowerInvariant();
            s = s.Replace("™", string.Empty).Replace("®", string.Empty).Replace("©", string.Empty);
            s = Regex.Replace(s, @"[^\p{L}\p{N}]+", " ");
            return s.Trim();
        }
    }
}
