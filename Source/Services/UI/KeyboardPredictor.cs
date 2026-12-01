using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace AnikiHelper.Services.UI
{
    internal enum SuggestionKind
    {
        Typed,
        Word,
        NextWord
    }

    internal sealed class KeyboardSuggestion
    {
        public string Display { get; set; }
        public string Word { get; set; }
        public string Result { get; set; }
        public SuggestionKind Kind { get; set; }
        public double Score { get; set; }
    }

    /// <summary>
    /// Word predictions for the controller keyboard. One general dictionary: an English word list
    /// (ESDB/SCOWL, ranked by how common each word is) plus single-word names from the game library
    /// (Mario, Zelda, Bandicoot...). Every suggestion you press goes into a personal dictionary,
    /// which is suggested first from then on, along with the word you usually type next.
    /// </summary>
    internal sealed class KeyboardPredictor
    {
        private const int MaxPersonal = 5000;
        private const int MaxFollowers = 12;

        private sealed class PersonalWord
        {
            public string Text;
            public int Count;
            public long LastTicks;
        }

        private readonly object gate = new object();
        private readonly Dictionary<string, PersonalWord> personal = new Dictionary<string, PersonalWord>(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, int>> followers = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> boost = new Dictionary<string, int>(StringComparer.Ordinal);
        private Dictionary<string, string> libraryWords = new Dictionary<string, string>(StringComparer.Ordinal);
        private string[] libraryKeys = new string[0];
        private string[] lexWords = new string[0];
        private byte[] lexTiers = new byte[0];
        private Dictionary<string, byte> lexTierOf = new Dictionary<string, byte>(StringComparer.Ordinal);
        private readonly string personalPath;
        private bool dirty;

        public KeyboardPredictor(string dataDir)
        {
            if (!string.IsNullOrEmpty(dataDir))
            {
                personalPath = Path.Combine(dataDir, "KeyboardPredictions", "personal.tsv");
            }

            var i = 0;
            foreach (var w in Split(CommonWords))
            {
                if (!boost.ContainsKey(w))
                {
                    boost[w] = i++;
                }
            }
        }

        // ---------------------------------------------------------------- loading

        public void LoadLexicon(Stream gz)
        {
            var words = new List<string>(80000);
            var tiers = new Dictionary<string, byte>(80000, StringComparer.Ordinal);
            using (var z = new GZipStream(gz, CompressionMode.Decompress))
            using (var r = new StreamReader(z, Encoding.UTF8))
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    var tab = line.IndexOf('\t');
                    if (tab <= 0)
                    {
                        continue;
                    }

                    var w = line.Substring(0, tab);
                    byte t;
                    if (!byte.TryParse(line.Substring(tab + 1), out t))
                    {
                        t = 4;
                    }

                    if (!tiers.ContainsKey(w))
                    {
                        tiers[w] = t;
                        words.Add(w);
                    }
                }
            }

            // Everyday words the general list misses or ranks too low.
            foreach (var w in Split(ExtraWords))
            {
                if (!tiers.ContainsKey(w))
                {
                    tiers[w] = 1;
                    words.Add(w);
                }
                else if (tiers[w] > 1)
                {
                    tiers[w] = 1;
                }
            }

            words.Sort(StringComparer.Ordinal);
            var tierArr = new byte[words.Count];
            for (var i = 0; i < words.Count; i++)
            {
                tierArr[i] = tiers[words[i]];
            }

            lock (gate)
            {
                lexWords = words.ToArray();
                lexTiers = tierArr;
                lexTierOf = tiers;
            }
        }

        public void LoadPersonal()
        {
            if (personalPath == null || !File.Exists(personalPath))
            {
                return;
            }

            try
            {
                lock (gate)
                {
                    foreach (var line in File.ReadAllLines(personalPath, Encoding.UTF8))
                    {
                        var p = line.Split('\t');
                        if (p.Length >= 4 && p[0] == "w")
                        {
                            int count;
                            long ticks;
                            int.TryParse(p[1], out count);
                            long.TryParse(p[2], out ticks);
                            var key = Normalize(p[3]);
                            if (key.Length > 0 && !key.Contains(' '))
                            {
                                personal[key] = new PersonalWord { Text = p[3], Count = Math.Max(1, count), LastTicks = ticks };
                            }
                        }
                        else if (p.Length >= 4 && p[0] == "f")
                        {
                            int count;
                            int.TryParse(p[3], out count);
                            AddFollower(p[1], p[2], Math.Max(1, count));
                        }
                    }
                }
            }
            catch
            {
            }
        }

        public void Save()
        {
            if (!dirty || personalPath == null)
            {
                return;
            }

            try
            {
                var lines = new List<string>();
                lock (gate)
                {
                    foreach (var p in personal.Values.OrderByDescending(p => p.LastTicks).Take(MaxPersonal))
                    {
                        lines.Add("w\t" + p.Count + "\t" + p.LastTicks + "\t" + p.Text);
                    }

                    foreach (var kv in followers)
                    {
                        foreach (var f in kv.Value)
                        {
                            lines.Add("f\t" + kv.Key + "\t" + f.Key + "\t" + f.Value);
                        }
                    }

                    dirty = false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(personalPath));
                File.WriteAllLines(personalPath, lines, Encoding.UTF8);
            }
            catch
            {
            }
        }

        /// <summary>Single words from game names that a normal dictionary wouldn't have.</summary>
        public void SetLibraryNames(IEnumerable<string> names)
        {
            var words = new Dictionary<string, string>(StringComparer.Ordinal);
            var tiers = lexTierOf;
            foreach (var name in names ?? Enumerable.Empty<string>())
            {
                foreach (var raw in name.Split(new[] { ' ', ':', '-', '/', '(', ')', '[', ']', ',', '.', '!', '?', '&', '+', '_', '~' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var w = TrimWord(raw);
                    var key = Normalize(w);
                    if (key.Length < 3 || key.Length > 20 || key.Contains(' ') || key.All(char.IsDigit))
                    {
                        continue;
                    }

                    // Ordinary words ("the", "legend", "world") already come from the dictionary.
                    byte tier;
                    if (tiers.TryGetValue(key, out tier) && tier <= 1)
                    {
                        continue;
                    }

                    string existing;
                    if (!words.TryGetValue(key, out existing) || (IsAllLower(existing) && !IsAllLower(w)))
                    {
                        words[key] = IsAllUpper(w) && w.Length > 4 ? Capitalize(w.ToLowerInvariant()) : w;
                    }
                }
            }

            var keys = words.Keys.ToArray();
            Array.Sort(keys, StringComparer.Ordinal);
            lock (gate)
            {
                libraryWords = words;
                libraryKeys = keys;
            }
        }

        /// <summary>A suggestion was pressed: remember the word (and what came before it).</summary>
        public void Learn(string word, string previous)
        {
            word = TrimWord(word ?? string.Empty);
            var key = Normalize(word);
            if (key.Length < 2 || key.Contains(' ') || word.Length > 30)
            {
                return;
            }

            lock (gate)
            {
                PersonalWord p;
                if (!personal.TryGetValue(key, out p))
                {
                    p = new PersonalWord { Text = word };
                    personal[key] = p;
                }
                else if (!string.Equals(p.Text, word, StringComparison.Ordinal) && !IsAllLower(word))
                {
                    p.Text = word; // keep the casing you used last ("Zelda", "PS5")
                }

                p.Count++;
                p.LastTicks = DateTime.UtcNow.Ticks;

                var prev = Normalize(TrimWord(previous ?? string.Empty));
                if (prev.Length > 0 && !prev.Contains(' '))
                {
                    AddFollower(prev, key, 1);
                }

                dirty = true;
            }
        }

        private void AddFollower(string prev, string next, int count)
        {
            Dictionary<string, int> map;
            if (!followers.TryGetValue(prev, out map))
            {
                map = new Dictionary<string, int>(StringComparer.Ordinal);
                followers[prev] = map;
            }

            int c;
            map.TryGetValue(next, out c);
            map[next] = c + count;
            if (map.Count > MaxFollowers)
            {
                map.Remove(map.OrderBy(kv => kv.Value).First().Key);
            }
        }

        // ---------------------------------------------------------------- predicting

        public List<KeyboardSuggestion> Predict(string input, int max)
        {
            input = input ?? string.Empty;
            var results = new List<KeyboardSuggestion>();
            lock (gate)
            {
                var lastSpace = input.LastIndexOf(' ');
                var token = input.Substring(lastSpace + 1);
                var before = input.Substring(0, lastSpace + 1);
                var prevWord = LastWord(before);
                Dictionary<string, int> next;
                followers.TryGetValue(Normalize(prevWord), out next);

                if (token.Length == 0)
                {
                    // Nothing typed for this word yet: what you usually type next, else your top words.
                    IEnumerable<KeyValuePair<string, double>> picks;
                    if (prevWord.Length > 0)
                    {
                        picks = (next ?? new Dictionary<string, int>()).Select(kv => new KeyValuePair<string, double>(kv.Key, kv.Value));
                    }
                    else
                    {
                        picks = personal.Select(kv => new KeyValuePair<string, double>(kv.Key, kv.Value.Count + RecencyBonus(kv.Value)));
                    }

                    foreach (var kv in picks.OrderByDescending(kv => kv.Value).Take(max))
                    {
                        var text = DisplayFor(kv.Key);
                        results.Add(new KeyboardSuggestion { Display = text, Word = text, Result = input + text + " ", Kind = SuggestionKind.NextWord, Score = kv.Value });
                    }

                    return results;
                }

                // Far left: exactly what you're typing, so any word can be added.
                results.Add(new KeyboardSuggestion { Display = token, Word = token, Result = before + token + " ", Kind = SuggestionKind.Typed, Score = double.MaxValue });

                var normToken = Normalize(token);
                if (normToken.Length == 0 || normToken.Contains(' '))
                {
                    return results;
                }

                var hits = new Dictionary<string, KeyboardSuggestion>(StringComparer.Ordinal);

                // 1. Your own words first.
                foreach (var kv in personal)
                {
                    if (kv.Key.Length > normToken.Length && kv.Key.StartsWith(normToken, StringComparison.Ordinal))
                    {
                        var s = 200 + Math.Log(1 + kv.Value.Count) * 12 + RecencyBonus(kv.Value) - (kv.Key.Length - normToken.Length) * 0.5;
                        Add(hits, kv.Key, MatchCase(kv.Value.Text, token), before, s);
                    }
                }

                // 2. Names from your library.
                var lib = libraryKeys;
                for (var i = LowerBound(lib, normToken); i < lib.Length && lib[i].StartsWith(normToken, StringComparison.Ordinal); i++)
                {
                    if (lib[i].Length > normToken.Length)
                    {
                        Add(hits, lib[i], MatchCase(libraryWords[lib[i]], token), before, 62 - (lib[i].Length - normToken.Length) * 1.4);
                    }
                }

                // 3. General English.
                var words = lexWords;
                var tiers = lexTiers;
                var scanned = 0;
                for (var i = LowerBound(words, normToken); i < words.Length && scanned < 6000; i++, scanned++)
                {
                    var w = words[i];
                    if (!w.StartsWith(normToken, StringComparison.Ordinal))
                    {
                        break;
                    }

                    if (w.Length == normToken.Length)
                    {
                        continue;
                    }

                    double s = 50 - tiers[i] * 9 - (w.Length - normToken.Length) * 1.6;
                    int rank;
                    if (boost.TryGetValue(w, out rank))
                    {
                        s += 34 - rank * 0.06;
                    }

                    Add(hits, w, MatchCase(w, token), before, s);
                }

                // Words you've typed after the previous word get a lift.
                if (next != null)
                {
                    foreach (var kv in next)
                    {
                        KeyboardSuggestion h;
                        if (hits.TryGetValue(kv.Key, out h))
                        {
                            h.Score += 60 + kv.Value * 5;
                        }
                    }
                }

                foreach (var h in hits.Values.OrderByDescending(x => x.Score))
                {
                    if (results.Count >= max)
                    {
                        break;
                    }

                    if (!results.Any(r => string.Equals(r.Display, h.Display, StringComparison.OrdinalIgnoreCase)))
                    {
                        results.Add(h);
                    }
                }
            }

            return results;
        }

        private string DisplayFor(string key)
        {
            PersonalWord p;
            if (personal.TryGetValue(key, out p))
            {
                return p.Text;
            }

            string lib;
            return libraryWords.TryGetValue(key, out lib) ? lib : key;
        }

        private static double RecencyBonus(PersonalWord p)
        {
            var days = (DateTime.UtcNow - new DateTime(Math.Max(p.LastTicks, DateTime.MinValue.Ticks), DateTimeKind.Utc)).TotalDays;
            return days < 1 ? 8 : days < 7 ? 4 : days < 30 ? 2 : 0;
        }

        private static void Add(Dictionary<string, KeyboardSuggestion> into, string key, string display, string before, double score)
        {
            KeyboardSuggestion existing;
            if (into.TryGetValue(key, out existing))
            {
                if (score > existing.Score)
                {
                    existing.Score = score;
                }

                return;
            }

            into[key] = new KeyboardSuggestion { Display = display, Word = display, Result = before + display + " ", Kind = SuggestionKind.Word, Score = score };
        }

        private static string LastWord(string text)
        {
            var parts = (text ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? string.Empty : TrimWord(parts[parts.Length - 1]);
        }

        private static int LowerBound(string[] arr, string key)
        {
            int lo = 0, hi = arr.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) >> 1;
                if (string.CompareOrdinal(arr[mid], key) < 0) lo = mid + 1; else hi = mid;
            }

            return lo;
        }

        private static string MatchCase(string word, string typed)
        {
            if (string.IsNullOrEmpty(typed) || string.IsNullOrEmpty(word))
            {
                return word;
            }

            if (typed.Length > 1 && typed.Any(char.IsLetter) && IsAllUpper(typed))
            {
                return word.ToUpperInvariant();
            }

            if (char.IsUpper(typed[0]) && char.IsLower(word[0]))
            {
                return Capitalize(word);
            }

            return word;
        }

        // ---------------------------------------------------------------- text helpers

        public static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }

            var d = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(d.Length);
            var space = true;
            foreach (var ch in d)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark || ch == '\'' || ch == '’')
                {
                    continue;
                }

                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    space = false;
                }
                else if (!space)
                {
                    sb.Append(' ');
                    space = true;
                }
            }

            return sb.ToString().Trim();
        }

        private static string TrimWord(string w)
        {
            var start = 0;
            var end = w.Length;
            while (start < end && !char.IsLetterOrDigit(w[start])) start++;
            while (end > start && !char.IsLetterOrDigit(w[end - 1])) end--;
            return w.Substring(start, end - start);
        }

        private static string Capitalize(string w)
        {
            return w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w.Substring(1);
        }

        private static bool IsAllLower(string s)
        {
            return s.All(c => !char.IsLetter(c) || char.IsLower(c));
        }

        private static bool IsAllUpper(string s)
        {
            return s.All(c => !char.IsLetter(c) || char.IsUpper(c));
        }

        private static IEnumerable<string> Split(string s)
        {
            return s.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToLowerInvariant());
        }

        // Most common English words, roughly by frequency (ranked first among plain words).
        private const string CommonWords = @"
the be to of and a in that have it for not on with he as you do at this but his by from they we say her she or
an will my one all would there their what so up out if about who get which go me when make can like time no just him
know take people into year your good some could them see other than then now look only come its over think also back
after use two how our work first well way even new want because any these give day most us is was are been has had
were said did got made went came took knew thought told found gave left felt seemed being does doing done going
coming getting making taking playing played play game games music song songs love life world never really still
here where why very much more many before through down should own same another while last long great little old big
high different small large next early young important few public bad right best better sure free real
full special easy clear recent certain personal open red difficult available likely short single current
wrong past fine common happy serious ready simple left dark blue green black white night home house man woman
child school family friend friends group country problem hand part place case week company system program question
number point fact something nothing everything anything someone everyone anyone always often sometimes again
around away together between under against without within during until though although however yet both each
either every such those need feel become leave put mean keep let begin seem help talk turn start show hear run move
live believe hold bring happen write provide sit stand lose pay meet include continue set learn change lead
understand watch follow stop create speak read allow add spend grow open walk win offer remember consider appear buy
wait serve die send expect build stay fall cut reach kill remain suggest raise pass sell require decide pull tonight
today tomorrow yesterday morning evening weekend online top
";

        // Everyday vocabulary (music, games, internet) that the word list ranks too low or lacks.
        private const string ExtraWords = @"
music song songs album albums artist artists band playlist playlists track tracks lyrics remix remixes cover acoustic
live remastered deluxe edition version instrumental karaoke single ep mixtape feat featuring radio podcast episode
chill lofi beats hip hop rap trap drill rnb soul funk jazz blues rock metal punk indie alternative pop kpop jpop
electronic edm house techno trance dubstep ambient classical orchestra piano guitar vocals country folk reggae
reggaeton latin afrobeats gospel disco synthwave phonk soundtrack ost anthem ballad workout focus study sleep party
throwback oldies hits greatest mix slowed reverb sped nightcore mashup concert unplugged freestyle
game games gaming gamer gameplay multiplayer singleplayer coop couch splitscreen online battle royale shooter fps rpg
jrpg mmo mmorpg moba rts roguelike roguelite metroidvania platformer puzzle racing fighting sports simulator
simulation sandbox survival horror adventure action strategy tactics open world souls soulslike arcade retro indie
remake remastered definitive complete goty ultimate collection trilogy anthology season dlc expansion bundle demo
beta achievements trophies speedrun walkthrough guide boss level quest mission campaign story mode ranked controller
keyboard mouse steam xbox playstation nintendo switch emulator console handheld legend chronicles saga origins
reloaded unleashed warfare kingdom dragon dungeon knight hero zombie galaxy cyberpunk ninja samurai pirate mech robot
monster hunter kart racer drift youtube twitch netflix spotify discord reddit google wiki trailer review tutorial
funny memes reaction stream streamer highlights
";
    }
}
