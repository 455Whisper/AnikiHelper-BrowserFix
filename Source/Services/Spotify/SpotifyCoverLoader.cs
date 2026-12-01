using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AnikiHelper.Services.Spotify
{
    /// <summary>
    /// Loads Spotify cover art for the panel's Images. Binding a URL straight to Image.Source makes
    /// WPF start every download at once (a playlist can have 1000+ rows), and the ones that fail
    /// stay blank for good. This downloads a few at a time, retries, decodes at the size shown and
    /// keeps each cover in memory so the same album is fetched once.
    /// Use: <Image sp:SpotifyCoverLoader.Url='{Binding ImageUrl}' sp:SpotifyCoverLoader.DecodeWidth='120'/>
    /// </summary>
    public static class SpotifyCoverLoader
    {
        public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
            "Url", typeof(string), typeof(SpotifyCoverLoader), new PropertyMetadata(null, OnUrlChanged));

        public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.RegisterAttached(
            "DecodeWidth", typeof(int), typeof(SpotifyCoverLoader), new PropertyMetadata(120));

        private const int MaxCached = 1500;
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(6);
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, BitmapSource> Cache = new Dictionary<string, BitmapSource>();
        private static readonly LinkedList<string> Order = new LinkedList<string>();
        private static readonly Dictionary<string, Task<BitmapSource>> Pending = new Dictionary<string, Task<BitmapSource>>();
        private static HttpClient http;

        // While the panel slides open/closed, covers that finish loading wait and are applied
        // together afterwards: each one would otherwise force a full redraw of the
        // (transparent) panel window mid-slide, which makes the motion stutter.
        private static DateTime holdUntilUtc = DateTime.MinValue;
        private static readonly List<Action> Held = new List<Action>();
        private static DispatcherTimer flushTimer;

        /// <summary>Delay applying loaded covers for <paramref name="milliseconds"/> (UI thread).</summary>
        public static void Hold(int milliseconds)
        {
            var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
            if (until > holdUntilUtc)
            {
                holdUntilUtc = until;
            }

            EnsureFlushTimer();
        }

        private static void Apply(Action apply)
        {
            if (DateTime.UtcNow < holdUntilUtc)
            {
                Held.Add(apply);
                EnsureFlushTimer();
                return;
            }

            apply();
        }

        private static void EnsureFlushTimer()
        {
            if (flushTimer == null)
            {
                flushTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(60) };
                flushTimer.Tick += (s, e) =>
                {
                    if (DateTime.UtcNow < holdUntilUtc)
                    {
                        return;
                    }

                    flushTimer.Stop();
                    var pending = Held.ToArray();
                    Held.Clear();
                    foreach (var apply in pending)
                    {
                        try { apply(); } catch { }
                    }
                };
            }

            if (!flushTimer.IsEnabled)
            {
                flushTimer.Start();
            }
        }

        public static string GetUrl(DependencyObject o) => (string)o.GetValue(UrlProperty);
        public static void SetUrl(DependencyObject o, string value) => o.SetValue(UrlProperty, value);
        public static int GetDecodeWidth(DependencyObject o) => (int)o.GetValue(DecodeWidthProperty);
        public static void SetDecodeWidth(DependencyObject o, int value) => o.SetValue(DecodeWidthProperty, value);

        private static async void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var image = d as Image;
            if (image == null)
            {
                return;
            }

            var url = e.NewValue as string;
            image.Source = null;
            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }

            var width = Math.Max(32, GetDecodeWidth(image));
            var key = width + "|" + url;
            BitmapSource cached;
            lock (Sync)
            {
                Cache.TryGetValue(key, out cached);
            }

            if (cached != null)
            {
                Apply(() =>
                {
                    if (string.Equals(GetUrl(image), url, StringComparison.Ordinal))
                    {
                        image.Source = cached;
                    }
                });
                return;
            }

            try
            {
                var bitmap = await GetAsync(url, width, key);
                // The row may have been reused for another song while this downloaded.
                if (bitmap != null)
                {
                    Apply(() =>
                    {
                        if (string.Equals(GetUrl(image), url, StringComparison.Ordinal))
                        {
                            image.Source = bitmap;
                        }
                    });
                }
            }
            catch
            {
            }
        }

        private static Task<BitmapSource> GetAsync(string url, int width, string key)
        {
            lock (Sync)
            {
                Task<BitmapSource> task;
                if (Pending.TryGetValue(key, out task))
                {
                    return task;
                }

                task = Task.Run(() => LoadAsync(url, width, key));
                Pending[key] = task;
                return task;
            }
        }

        private static async Task<BitmapSource> LoadAsync(string url, int width, string key)
        {
            try
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        byte[] bytes;
                        await Gate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            bytes = await Client().GetByteArrayAsync(url).ConfigureAwait(false);
                        }
                        finally
                        {
                            Gate.Release();
                        }

                        var bitmap = new BitmapImage();
                        using (var stream = new MemoryStream(bytes))
                        {
                            bitmap.BeginInit();
                            bitmap.CacheOption = BitmapCacheOption.OnLoad;
                            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                            bitmap.DecodePixelWidth = width;
                            bitmap.StreamSource = stream;
                            bitmap.EndInit();
                        }

                        bitmap.Freeze();
                        Remember(key, bitmap);
                        return bitmap;
                    }
                    catch
                    {
                        await Task.Delay(700 * (attempt + 1)).ConfigureAwait(false);
                    }
                }

                return null;
            }
            finally
            {
                lock (Sync)
                {
                    Pending.Remove(key);
                }
            }
        }

        private static void Remember(string key, BitmapSource bitmap)
        {
            lock (Sync)
            {
                if (Cache.ContainsKey(key))
                {
                    return;
                }

                Cache[key] = bitmap;
                Order.AddLast(key);
                while (Order.Count > MaxCached)
                {
                    Cache.Remove(Order.First.Value);
                    Order.RemoveFirst();
                }
            }
        }

        private static HttpClient Client()
        {
            if (http == null)
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            }

            return http;
        }
    }
}
