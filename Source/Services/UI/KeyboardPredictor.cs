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
        Word,
        NextWord,
        Phrase
    }

    internal sealed class KeyboardSuggestion
    {
        public string Display { get; set; }
        public string Result { get; set; }
        public SuggestionKind Kind { get; set; }
        public double Score { get; set; }
    }

    /// <summary>
    /// Word and title predictions for the controller keyboard. Sources, best first: things you've
    /// searched before, your game library's titles, music names seen in the Spotify panel, then an
    /// English word list (ESDB/SCOWL, ranked by how common each word is) with extra music and
    /// gaming vocabulary.
    /// </summary>
    internal sealed class KeyboardPredictor
    {
        private const int SrcGame = 1;
        private const int SrcMusic = 2;
        private const int SrcHistory = 4;
        private const int MaxMusicPhrases = 3000;
        private const int MaxHistory = 400;

        private sealed class Phrase
        {
            public string Text;
            public string Norm;
            public string[] NormWords;
            public string[] OrigWords;
            public int Src;
            public int Count;
            public long LastTicks;
            public bool MusicContext;
        }

        private sealed class DynWord
        {
            public string Text;
            public int Src;
            public int Count;
        }

        private readonly object gate = new object();
        private readonly Dictionary<string, Phrase> phrases = new Dictionary<string, Phrase>(StringComparer.Ordinal);
        private readonly Dictionary<string, DynWord> dynWords = new Dictionary<string, DynWord>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> boost = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly HashSet<string> musicTerms = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> gameTerms = new HashSet<string>(StringComparer.Ordinal);
        private string[] lexWords = new string[0];
        private byte[] lexTiers = new byte[0];
        private Dictionary<string, byte> lexTierOf = new Dictionary<string, byte>(StringComparer.Ordinal);
        private readonly string historyPath;
        private readonly string musicPath;
        private bool dirty;

        public KeyboardPredictor(string dataDir)
        {
            if (!string.IsNullOrEmpty(dataDir))
            {
                var dir = Path.Combine(dataDir, "KeyboardPredictions");
                historyPath = Path.Combine(dir, "history.tsv");
                musicPath = Path.Combine(dir, "music.txt");
            }

            var i = 0;
            foreach (var w in Split(CommonWords))
            {
                if (!boost.ContainsKey(w))
                {
                    boost[w] = i++;
                }
            }

            foreach (var w in Split(MusicWords))
            {
                musicTerms.Add(w);
            }

            foreach (var w in Split(GamingWords))
            {
                gameTerms.Add(w);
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

            // Vocabulary the general list misses or ranks too low.
            foreach (var w in musicTerms.Concat(gameTerms))
            {
                if (!tiers.ContainsKey(w))
                {
                    tiers[w] = 1;
                    words.Add(w);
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

        public void LoadSaved()
        {
            try
            {
                if (historyPath != null && File.Exists(historyPath))
                {
                    foreach (var line in File.ReadAllLines(historyPath, Encoding.UTF8))
                    {
                        var p = line.Split('\t');
                        if (p.Length < 4)
                        {
                            continue;
                        }

                        int count;
                        long ticks;
                        int.TryParse(p[1], out count);
                        long.TryParse(p[2], out ticks);
                        AddHistoryCore(p[3], p[0] == "m", Math.Max(1, count), ticks);
                    }
                }

                if (musicPath != null && File.Exists(musicPath))
                {
                    AddMusic(File.ReadAllLines(musicPath, Encoding.UTF8), false);
                }
            }
            catch
            {
            }

            dirty = false;
        }

        public void Save()
        {
            if (!dirty || historyPath == null)
            {
                return;
            }

            try
            {
                List<Phrase> hist;
                List<string> music;
                lock (gate)
                {
                    hist = phrases.Values.Where(p => (p.Src & SrcHistory) != 0)
                        .OrderByDescending(p => p.LastTicks).Take(MaxHistory).ToList();
                    music = phrases.Values.Where(p => (p.Src & SrcMusic) != 0)
                        .OrderByDescending(p => p.LastTicks).Take(MaxMusicPhrases).Select(p => p.Text).ToList();
                    dirty = false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(historyPath));
                File.WriteAllLines(historyPath, hist.Select(p =>
                    (p.MusicContext ? "m" : "g") + "\t" + p.Count + "\t" + p.LastTicks + "\t" + p.Text.Replace('\t', ' ')), Encoding.UTF8);
                File.WriteAllLines(musicPath, music, Encoding.UTF8);
            }
            catch
            {
            }
        }

        public void SetGames(IEnumerable<string> names)
        {
            lock (gate)
            {
                foreach (var p in phrases.Values)
                {
                    p.Src &= ~SrcGame;
                }

                foreach (var name in names ?? Enumerable.Empty<string>())
                {
                    AddPhrase(name, SrcGame, 0);
                }

                foreach (var key in phrases.Where(kv => kv.Value.Src == 0).Select(kv => kv.Key).ToList())
                {
                    phrases.Remove(key);
                }
            }
        }

        public void AddMusic(IEnumerable<string> names, bool markDirty = true)
        {
            var now = DateTime.UtcNow.Ticks;
            lock (gate)
            {
                foreach (var name in names ?? Enumerable.Empty<string>())
                {
                    if (AddPhrase(name, SrcMusic, now) && markDirty)
                    {
                        dirty = true;
                    }
                }

                var music = phrases.Values.Where(p => (p.Src & SrcMusic) != 0).ToList();
                if (music.Count > MaxMusicPhrases + 200)
                {
                    foreach (var p in music.OrderBy(p => p.LastTicks).Take(music.Count - MaxMusicPhrases))
                    {
                        p.Src &= ~SrcMusic;
                        if (p.Src == 0)
                        {
                            phrases.Remove(p.Norm);
                        }
                    }
                }
            }
        }

        /// <summary>Remembers a confirmed search so it's offered first next time.</summary>
        public void Learn(string text, bool music)
        {
            text = (text ?? string.Empty).Trim();
            if (text.Length < 2 || text.Length > 120)
            {
                return;
            }

            lock (gate)
            {
                AddHistoryCore(text, music, 1, DateTime.UtcNow.Ticks);
                dirty = true;
            }
        }

        private void AddHistoryCore(string text, bool music, int count, long ticks)
        {
            lock (gate)
            {
                var norm = Normalize(text);
                if (norm.Length < 2)
                {
                    return;
                }

                Phrase p;
                if (!phrases.TryGetValue(norm, out p))
                {
                    AddPhrase(text, SrcHistory, ticks);
                    if (!phrases.TryGetValue(norm, out p))
                    {
                        return;
                    }

                    p.Count = 0;
                }

                p.Src |= SrcHistory;
                p.Count += count;
                p.LastTicks = Math.Max(p.LastTicks, ticks);
                p.MusicContext = music;
                foreach (var w in p.OrigWords)
                {
                    AddDynWord(w, SrcHistory, count, true);
                }
            }
        }

        private bool AddPhrase(string text, int src, long ticks)
        {
            text = CleanDisplay(text);
            if (text.Length < 2 || text.Length > 140)
            {
                return false;
            }

            var norm = Normalize(text);
            if (norm.Length < 2)
            {
                return false;
            }

            Phrase p;
            var added = false;
            if (!phrases.TryGetValue(norm, out p))
            {
                var orig = new List<string>();
                var nw = new List<string>();
                foreach (var raw in text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var o = TrimWord(raw);
                    var n = Normalize(o);
                    if (n.Length == 0 || n.Contains(' '))
                    {
                        continue;
                    }

                    orig.Add(o);
                    nw.Add(n);
                }

                p = new Phrase { Text = text, Norm = norm, NormWords = nw.ToArray(), OrigWords = orig.ToArray() };
                phrases[norm] = p;
                added = true;
            }

            if ((p.Src & src) == 0)
            {
                added = true;
            }

            p.Src |= src;
            p.LastTicks = Math.Max(p.LastTicks, ticks);
            if (src != SrcHistory)
            {
                foreach (var w in p.OrigWords)
                {
                    AddDynWord(w, src, 1, false);
                }
            }

            return added;
        }

        private void AddDynWord(string word, int src, int count, bool always)
        {
            var lower = Normalize(word);
            if (lower.Length < 3 || lower.Contains(' '))
            {
                return;
            }

            // Titles are full of "the", "of", "and"... only names worth suggesting are kept, so a
            // game called "The Witcher" doesn't turn every "th" into a capital "The".
            byte tier;
            if (!always && lexTierOf.TryGetValue(lower, out tier) && tier <= 1)
            {
                return;
            }

            DynWord d;
            if (!dynWords.TryGetValue(lower, out d))
            {
                d = new DynWord { Text = word };
                dynWords[lower] = d;
            }
            else if (IsAllLower(d.Text) && !IsAllLower(word))
            {
                d.Text = word;
            }

            d.Src |= src;
            d.Count += count;
        }

        // ---------------------------------------------------------------- predicting

        public List<KeyboardSuggestion> Predict(string input, bool music, int max)
        {
            input = input ?? string.Empty;
            var results = new List<KeyboardSuggestion>();
            lock (gate)
            {
                if (input.Trim().Length == 0)
                {
                    // Nothing typed yet: recent searches (from this kind of search first).
                    foreach (var p in phrases.Values.Where(p => (p.Src & SrcHistory) != 0)
                        .OrderByDescending(p => (p.MusicContext == music ? 1 : 0))
                        .ThenByDescending(p => p.LastTicks).Take(max))
                    {
                        results.Add(new KeyboardSuggestion { Display = p.Text, Result = p.Text, Kind = SuggestionKind.Phrase, Score = 1 });
                    }

                    return results;
                }

                var endsWithSpace = input.EndsWith(" ", StringComparison.Ordinal);
                var lastSpace = input.LastIndexOf(' ');
                var token = input.Substring(lastSpace + 1);
                var before = input.Substring(0, lastSpace + 1);
                var normInput = Normalize(input);
                var tokens = normInput.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var normToken = Normalize(token);

                var phraseHits = new List<KeyboardSuggestion>();
                var nextWords = new Dictionary<string, KeyboardSuggestion>(StringComparer.OrdinalIgnoreCase);
                if (normInput.Length >= 2 && tokens.Length > 0)
                {
                    foreach (var p in phrases.Values)
                    {
                        if (p.Norm == normInput)
                        {
                            continue;
                        }

                        var srcBoost = SourceBoost(p, music);
                        double score = -1;
                        if (p.Norm.StartsWith(normInput, StringComparison.Ordinal))
                        {
                            score = 130 + srcBoost;
                        }
                        else if (MatchesWordStarts(p.NormWords, tokens, endsWithSpace))
                        {
                            score = 95 + srcBoost;
                        }

                        if (score > 0)
                        {
                            score -= Math.Min(25, (p.Norm.Length - normInput.Length) * 0.25);
                            phraseHits.Add(new KeyboardSuggestion { Display = p.Text, Result = p.Text, Kind = SuggestionKind.Phrase, Score = score });
                        }

                        // After a space: the word that follows in titles that start like this.
                        if (endsWithSpace && p.NormWords.Length > tokens.Length && StartsWithWords(p.NormWords, tokens))
                        {
                            var next = p.OrigWords[tokens.Length];
                            var s = 80 + srcBoost;
                            KeyboardSuggestion existing;
                            if (!nextWords.TryGetValue(next, out existing) || existing.Score < s)
                            {
                                nextWords[next] = new KeyboardSuggestion { Display = next, Result = input + next + " ", Kind = SuggestionKind.NextWord, Score = s };
                            }
                        }
                    }
                }

                var wordHits = new Dictionary<string, KeyboardSuggestion>(StringComparer.OrdinalIgnoreCase);
                if (!endsWithSpace && normToken.Length >= 1 && !normToken.Contains(' '))
                {
                    // Names from history, games and music.
                    foreach (var kv in dynWords)
                    {
                        if (kv.Key.Length <= normToken.Length || !kv.Key.StartsWith(normToken, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var d = kv.Value;
                        double s = 55;
                        if ((d.Src & SrcHistory) != 0) s += 30 + Math.Min(15, Math.Log(1 + d.Count) * 6);
                        if ((d.Src & SrcGame) != 0) s += music ? 8 : 22;
                        if ((d.Src & SrcMusic) != 0) s += music ? 22 : 8;
                        s -= (kv.Key.Length - normToken.Length) * 0.8;
                        AddWord(wordHits, MatchCase(d.Text, token, true), before, s);
                    }

                    // General English (+ music / gaming vocabulary).
                    var words = lexWords;
                    var tiers = lexTiers;
                    var lo = LowerBound(words, normToken);
                    var scanned = 0;
                    for (var i = lo; i < words.Length && scanned < 6000; i++, scanned++)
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

                        if (musicTerms.Contains(w)) s += music ? 22 : 6;
                        if (gameTerms.Contains(w)) s += music ? 4 : 14;
                        AddWord(wordHits, MatchCase(w, token, false), before, s);
                    }
                }

                // Up to 3 full titles, the rest single words, best first.
                var phrasePick = phraseHits.OrderByDescending(x => x.Score)
                    .GroupBy(x => x.Display, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).Take(3).ToList();
                var wordPick = wordHits.Values.Concat(nextWords.Values).OrderByDescending(x => x.Score).ToList();
                foreach (var s in phrasePick.Concat(wordPick).OrderByDescending(x => x.Score))
                {
                    if (results.Count >= max)
                    {
                        break;
                    }

                    if (results.Any(r => string.Equals(r.Display, s.Display, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    results.Add(s);
                }
            }

            return results;
        }

        private static void AddWord(Dictionary<string, KeyboardSuggestion> into, string word, string before, double score)
        {
            KeyboardSuggestion existing;
            if (into.TryGetValue(word, out existing))
            {
                existing.Score = Math.Max(existing.Score, score) + 4;
                return;
            }

            into[word] = new KeyboardSuggestion { Display = word, Result = before + word + " ", Kind = SuggestionKind.Word, Score = score };
        }

        private static double SourceBoost(Phrase p, bool music)
        {
            double s = 0;
            if ((p.Src & SrcHistory) != 0) s += 30 + Math.Min(20, Math.Log(1 + p.Count) * 8) + (p.MusicContext == music ? 10 : 0);
            if ((p.Src & SrcGame) != 0) s += music ? 0 : 18;
            if ((p.Src & SrcMusic) != 0) s += music ? 18 : 0;
            return s;
        }

        private static bool MatchesWordStarts(string[] words, string[] tokens, bool lastComplete)
        {
            var wi = 0;
            for (var t = 0; t < tokens.Length; t++)
            {
                var found = false;
                var complete = lastComplete || t < tokens.Length - 1;
                for (; wi < words.Length; wi++)
                {
                    if (complete ? words[wi] == tokens[t] : (tokens[t].Length >= 2 && words[wi].StartsWith(tokens[t], StringComparison.Ordinal)))
                    {
                        found = true;
                        wi++;
                        break;
                    }
                }

                if (!found)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool StartsWithWords(string[] words, string[] tokens)
        {
            for (var i = 0; i < tokens.Length; i++)
            {
                if (words[i] != tokens[i])
                {
                    return false;
                }
            }

            return true;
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

        private static string MatchCase(string word, string typed, bool keepOwn)
        {
            if (string.IsNullOrEmpty(typed) || string.IsNullOrEmpty(word))
            {
                return word;
            }

            if (typed.Length > 1 && typed.All(c => !char.IsLetter(c) || char.IsUpper(c)) && typed.Any(char.IsLetter))
            {
                return word.ToUpperInvariant();
            }

            if (char.IsUpper(typed[0]) && char.IsLower(word[0]))
            {
                return char.ToUpperInvariant(word[0]) + word.Substring(1);
            }

            return keepOwn ? word : word;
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
                var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (cat == UnicodeCategory.NonSpacingMark || ch == '\'' || ch == '’')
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

        private static string CleanDisplay(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(s.Length);
            var space = false;
            foreach (var ch in s.Trim())
            {
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    if (!space) sb.Append(' ');
                    space = true;
                }
                else
                {
                    sb.Append(ch);
                    space = false;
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

        private static bool IsAllLower(string s)
        {
            return s.All(c => !char.IsLetter(c) || char.IsLower(c));
        }

        private static IEnumerable<string> Split(string s)
        {
            return s.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToLowerInvariant());
        }

        // Most common English words, roughly by frequency (ranks first among plain words).
        private const string CommonWords = @"
the be to of and a in that have it for not on with he as you do at this but his by from they we say her she or
an will my one all would there their what so up out if about who get which go me when make can like time no just him
know take people into year your good some could them see other than then now look only come its over think also back
after use two how our work first well way even new want because any these give day most us is was are been has had
were said did got made went came took knew thought told found gave left felt seemed being does doing done going
coming getting making taking playing played play game games music song songs love life world never really still
here where why very much more many before through down should own same another while last long great little old big
high different small large next early young important few public bad right bad able best better sure free real
full special easy clear recent certain personal open red difficult available likely short single medical current
wrong private past foreign fine common poor natural significant similar hot dead central happy serious ready simple
left physical general environmental financial blue democratic dark various entire close legal religious cold final
main green nice huge popular traditional cultural night home house man woman child world school state family student
group country problem hand part place case week company system program question number point government fact
something nothing everything anything someone everyone anyone always often sometimes again around away together
between under against without within during until though although however yet both each either every such those
need feel become leave put mean keep let begin seem help talk turn start show hear run move live believe hold bring
happen write provide sit stand lose pay meet include continue set learn change lead understand watch follow stop
create speak read allow add spend grow open walk win offer remember consider appear buy wait serve die send expect
build stay fall cut reach kill remain suggest raise pass sell require report decide pull tonight today tomorrow
yesterday morning evening weekend best first last free online new top
";

        private const string MusicWords = @"
music song songs album albums artist artists band playlist playlists track tracks lyrics remix remixes cover covers
acoustic live remastered remaster deluxe edition version instrumental karaoke single singles ep mixtape feat featuring
radio station podcast podcasts episode episodes chill lofi lo-fi beats beat hip hop rap trap drill rnb soul funk jazz
blues rock metal punk grunge indie alternative pop kpop jpop electronic edm house techno trance dubstep drum bass dnb
ambient classical orchestra piano guitar violin vocal vocals country folk reggae reggaeton latin afrobeats gospel disco
synthwave vaporwave phonk soundtrack ost score anthem ballad workout focus study sleep party summer throwback
oldies hits greatest essentials mix daily discover weekly release radar liked favourites favorites slowed reverb
sped nightcore bootleg mashup tour concert unplugged session sessions demo bonus intro outro interlude freestyle
";

        private const string GamingWords = @"
game games gaming gamer gameplay multiplayer singleplayer coop co-op couch splitscreen split screen local online
battle royale shooter fps rpg jrpg mmo mmorpg moba rts roguelike roguelite metroidvania platformer puzzle racing
fighting sports simulator simulation sandbox survival horror adventure action strategy tactics turn based open
world souls soulslike arcade retro indie remake remastered definitive complete edition goty ultimate deluxe collection
trilogy anthology season dlc expansion bundle demo beta early access achievements trophies speedrun walkthrough
guide boss level levels quest quests mission missions campaign story mode ranked casual controller keyboard mouse
steam xbox playstation nintendo switch epic gog emulator emulation rom roms console handheld pc legend legends
chronicles saga origins rising revenge return reloaded resurrection redux unleashed warfare war wars kingdom kingdoms
dragon dragons dungeon dungeons knight knights hero heroes zombie zombies space galaxy star stars cyber cyberpunk
dark souls ninja samurai pirate pirates mech robot robots monster monsters hunter hunters party kart racer drift
";
    }
}
