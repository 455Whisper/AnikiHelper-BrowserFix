using Playnite.SDK;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AnikiHelper.Services.Library
{
    /// <summary>
    /// Applies a CSV of features to the library (only adds; never removes). Columns, by header:
    ///   Id (optional, Playnite game id) · Name · Platform (", "-separated; "No platform"; empty = any)
    ///   · AddFeatures (";"-separated feature names).
    /// Rows match by Id when present, otherwise by exact name (case-insensitive) and platform; every
    /// matching copy (duplicates, hidden ones) gets the features. Missing features are created.
    /// </summary>
    public static class GameFeatureImporter
    {
        public sealed class Result
        {
            public int Rows;
            public int GamesChanged;
            public int FeaturesAdded;
            public int AlreadyHad;
            public int FeaturesCreated;
            public List<string> NotFound = new List<string>();
        }

        public static Result Import(IPlayniteAPI api, string path)
        {
            var table = ParseCsv(File.ReadAllText(path, Encoding.UTF8));
            if (table.Count < 2)
            {
                throw new InvalidOperationException("the file has no rows");
            }

            var header = table[0].Select(h => (h ?? string.Empty).Trim().ToLowerInvariant()).ToList();
            Func<string[], int> col = names => header.FindIndex(h => names.Contains(h));
            var idCol = col(new[] { "id", "gameid" });
            var nameCol = col(new[] { "name", "game" });
            var platformCol = col(new[] { "platform", "platforms" });
            var featureCol = col(new[] { "addfeatures", "features", "feature" });
            if (featureCol < 0 || (nameCol < 0 && idCol < 0))
            {
                throw new InvalidOperationException("the file needs a Name (or Id) column and an AddFeatures column");
            }

            var games = api.Database.Games.ToList();
            var byId = games.ToDictionary(g => g.Id);
            var byName = games.GroupBy(g => (g.Name ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
                              .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var features = api.Database.Features.ToList();
            var result = new Result();
            var changed = new Dictionary<Guid, Game>();

            using (api.Database.BufferedUpdate())
            {
                foreach (var row in table.Skip(1))
                {
                    Func<int, string> cell = i => i >= 0 && i < row.Length ? (row[i] ?? string.Empty).Trim() : string.Empty;
                    var wanted = cell(featureCol).Split(';').Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
                    var name = cell(nameCol);
                    if (wanted.Count == 0 || (name.Length == 0 && cell(idCol).Length == 0))
                    {
                        continue;
                    }

                    result.Rows++;
                    var targets = new List<Game>();
                    Guid id;
                    Game byIdGame;
                    if (Guid.TryParse(cell(idCol), out id) && byId.TryGetValue(id, out byIdGame))
                    {
                        targets.Add(byIdGame);
                    }
                    else
                    {
                        List<Game> named;
                        if (byName.TryGetValue(name, out named))
                        {
                            var platforms = cell(platformCol);
                            targets.AddRange(named.Where(g => PlatformMatches(g, platforms)));
                        }
                    }

                    if (targets.Count == 0)
                    {
                        result.NotFound.Add(name + (cell(platformCol).Length > 0 ? " (" + cell(platformCol) + ")" : string.Empty));
                        continue;
                    }

                    foreach (var featureName in wanted)
                    {
                        var feature = features.FirstOrDefault(f => string.Equals(f.Name, featureName, StringComparison.OrdinalIgnoreCase));
                        if (feature == null)
                        {
                            feature = api.Database.Features.Add(featureName);
                            features.Add(feature);
                            result.FeaturesCreated++;
                        }

                        foreach (var game in targets)
                        {
                            if (game.FeatureIds == null)
                            {
                                game.FeatureIds = new List<Guid>();
                            }

                            if (game.FeatureIds.Contains(feature.Id))
                            {
                                result.AlreadyHad++;
                                continue;
                            }

                            game.FeatureIds.Add(feature.Id);
                            result.FeaturesAdded++;
                            changed[game.Id] = game;
                        }
                    }
                }

                foreach (var game in changed.Values)
                {
                    api.Database.Games.Update(game);
                }
            }

            result.GamesChanged = changed.Count;
            return result;
        }

        private static bool PlatformMatches(Game game, string platforms)
        {
            if (string.IsNullOrWhiteSpace(platforms))
            {
                return true;
            }

            var names = game.Platforms?.Where(p => p != null).Select(p => p.Name?.Trim()).Where(n => !string.IsNullOrEmpty(n)).ToList()
                        ?? new List<string>();
            if (string.Equals(platforms.Trim(), "No platform", StringComparison.OrdinalIgnoreCase))
            {
                return names.Count == 0;
            }

            var wanted = platforms.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0);
            return wanted.Any(w => names.Any(n => string.Equals(n, w, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>RFC 4180 CSV: quoted fields, doubled quotes, newlines inside quotes.</summary>
        internal static List<string[]> ParseCsv(string text)
        {
            var rows = new List<string[]>();
            var row = new List<string>();
            var field = new StringBuilder();
            var quoted = false;
            text = (text ?? string.Empty).TrimStart('﻿');

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quoted)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else
                        {
                            quoted = false;
                        }
                    }
                    else
                    {
                        field.Append(c);
                    }
                }
                else if (c == '"')
                {
                    quoted = true;
                }
                else if (c == ',')
                {
                    row.Add(field.ToString());
                    field.Clear();
                }
                else if (c == '\n' || c == '\r')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    row.Add(field.ToString());
                    field.Clear();
                    if (row.Any(f => f.Length > 0))
                    {
                        rows.Add(row.ToArray());
                    }

                    row = new List<string>();
                }
                else
                {
                    field.Append(c);
                }
            }

            row.Add(field.ToString());
            if (row.Any(f => f.Length > 0))
            {
                rows.Add(row.ToArray());
            }

            return rows;
        }

        internal static string Csv(string value)
        {
            value = value ?? string.Empty;
            return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }
    }
}
