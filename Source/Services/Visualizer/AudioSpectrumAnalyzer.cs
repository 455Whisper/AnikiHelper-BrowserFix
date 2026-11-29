using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using Playnite.SDK;
using System;

namespace AnikiHelper.Services.Visualizer
{
    /// <summary>Latest analysed audio, smoothed for drawing.</summary>
    internal sealed class AudioFrame
    {
        public const int BandCount = 128;

        public readonly float[] Bands = new float[BandCount];
        public float Bass;
        public float Mid;
        public float Treble;
        public float Energy;
        /// <summary>1 right on a detected beat, decaying to 0.</summary>
        public float Beat;

        /// <summary>Voice range (about 250 Hz - 3.5 kHz) relative to its own recent range.</summary>
        public float Vocal;

        /// <summary>Any new sound starting (spectral flux), not just drums.</summary>
        public float Onset;

        /// <summary>
        /// How loud the music is right now (0 = silent, 1 = a typical loud chorus), not re-levelled
        /// per band like <see cref="Bands"/>. Quiet intros sit around 0.4-0.5, full beats near 1.
        /// </summary>
        public float Loudness;

        /// <summary>Loudness against the loudest level heard recently (used for colour).</summary>
        public float ColourLoudness;

        /// <summary>Number of linear FFT bins in <see cref="Spectrum"/>.</summary>
        public const int SpectrumBins = 2048;

        /// <summary>Width of one <see cref="Spectrum"/> bin in Hz (sample rate / 4096).</summary>
        public float SpectrumBinHz = 48000f / 4096;

        /// <summary>
        /// Raw linear spectrum like Unity's AudioSource.GetSpectrumData: a 4096-sample Blackman
        /// FFT (about 11.7 Hz per bin at 48 kHz), magnitude divided by the window sum, refreshed
        /// 50 times a second. Not re-levelled: loud low notes are far bigger than quiet highs.
        /// </summary>
        public readonly float[] Spectrum = new float[SpectrumBins];
    }

    /// <summary>
    /// Listens to whatever the PC is playing (WASAPI loopback on the default output),
    /// runs an FFT and turns it into 64 log-spaced bands plus bass/mid/treble levels.
    /// </summary>
    internal sealed class AudioSpectrumAnalyzer : IDisposable
    {
        // 1024 samples (~21 ms) per analysis, run every 256 new samples (~5 ms): low delay.
        private const int FftLength = 1024;
        private const int FftPower = 10;
        private const float MinFrequency = 50f;
        private const float MaxFrequency = 14000f;

        private readonly ILogger logger;
        private readonly object sync = new object();
        private readonly float[] ring = new float[FftLength];
        private readonly Complex[] fft = new Complex[FftLength];
        private readonly float[] window = new float[FftLength];
        private readonly float[] rawBands = new float[AudioFrame.BandCount];
        private readonly float[] latestBands = new float[AudioFrame.BandCount];
        private readonly float[] bandPeaks = new float[AudioFrame.BandCount];
        private readonly float[] bandFloors = new float[AudioFrame.BandCount];
        private readonly float[] previousLevels = new float[AudioFrame.BandCount];
        private float latestOnset;
        [ThreadStatic] private static bool captureThreadBoosted;
        private float latestMeanLevel;
        private float smoothMeanLevel;
        private float loudReference = LoudFloor;
        private float fixedReference = 0.48f;
        private float smoothColourLoudness;
        private const float LoudFloor = 0.30f;
        private DateTime lastLoudLogUtc = DateTime.MinValue;
        private float smoothLoudness;
        private float onsetPeak = 0.05f;
        private float smoothOnset;
        private readonly float[] smoothBands = new float[AudioFrame.BandCount];

        // Unity-style raw spectrum (see AudioFrame.Spectrum).
        private const int LongFftLength = 4096;
        private const int LongFftPower = 12;
        private readonly float[] longRing = new float[LongFftLength];
        private readonly Complex[] longFft = new Complex[LongFftLength];
        private readonly float[] longWindow = new float[LongFftLength];
        private readonly float[] latestSpectrum = new float[AudioFrame.SpectrumBins];
        private float longWindowSum = 1;
        private int longPosition;
        private int samplesSinceLongFft;

        private int ringPosition;
        private int samplesSinceFft;
        private int sampleRate = 48000;
        private DateTime lastDataUtc = DateTime.MinValue;
        private WasapiCapture capture;

        /// <summary>
        /// Loopback capture with a 10 ms buffer (NAudio's default is 100 ms, read in 50 ms
        /// chunks), so sound reaches the visualizer almost as soon as Windows plays it.
        /// </summary>
        private sealed class LowLatencyLoopbackCapture : WasapiCapture
        {
            public LowLatencyLoopbackCapture(MMDevice device)
                : base(device, false, 10)
            {
            }

            protected override NAudio.CoreAudioApi.AudioClientStreamFlags GetAudioClientStreamFlags()
            {
                return NAudio.CoreAudioApi.AudioClientStreamFlags.Loopback;
            }
        }

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint period);

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint period);

        private bool timerRaised;

        // Windows applies the output volume before loopback capture hears the sound, so a lower
        // volume would make the visualizer move less. Undo it: boost the captured audio by
        // exactly what the volume took away, so the motion looks the same at any volume.
        private MMDevice captureDevice;
        private AudioEndpointVolume captureVolume;
        private AudioEndpointVolumeNotificationDelegate volumeHandler;
        private volatile float inputGain = 1f;

        private void TrackVolume(MMDevice device)
        {
            try
            {
                captureVolume = device.AudioEndpointVolume;
                UpdateGain();
                volumeHandler = data => UpdateGain();
                captureVolume.OnVolumeNotification += volumeHandler;
                logger?.Info($"[AnikiHelper][Visualizer] Volume compensation gain {inputGain:0.00}x.");
            }
            catch (Exception ex)
            {
                inputGain = 1f;
                logger?.Warn(ex, "[AnikiHelper][Visualizer] Could not read the output volume.");
            }
        }

        private void UpdateGain()
        {
            try
            {
                var volume = captureVolume;
                if (volume == null)
                {
                    return;
                }

                // Volume in dB (0 at max, negative below). Cap the boost at 54 dB so a near-zero
                // volume doesn't blow up noise.
                var db = Math.Max(-54.0, Math.Min(0.0, volume.MasterVolumeLevel));
                inputGain = (float)Math.Pow(10, -db / 20);
            }
            catch
            {
            }
        }

        private void UntrackVolume()
        {
            try
            {
                if (captureVolume != null && volumeHandler != null)
                {
                    captureVolume.OnVolumeNotification -= volumeHandler;
                }
            }
            catch
            {
            }

            captureVolume = null;
            volumeHandler = null;
            try
            {
                captureDevice?.Dispose();
            }
            catch
            {
            }

            captureDevice = null;
        }

        // Time-domain bass: a 150 Hz low-pass filter, then loudness over the last ~5 ms.
        // This reacts almost instantly, unlike an FFT which always looks back over its window.
        private const int RmsWindow = 256;
        private double b0, b1, b2, a1, a2, x1, x2, y1, y2;
        private readonly double[] bassSquares = new double[RmsWindow];
        private double bassSquareSum;
        private int bassIndex;
        private float latestTimeBass;
        private float timeBassPeak = 0.02f;

        private float bassAverage;
        private float smoothTimeBass;
        private float beat;
        private DateTime lastBeatUtc = DateTime.MinValue;

        public AudioSpectrumAnalyzer(ILogger logger)
        {
            this.logger = logger;
            for (var i = 0; i < FftLength; i++)
            {
                window[i] = (float)(0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (FftLength - 1)));
            }

            for (var i = 0; i < bandPeaks.Length; i++)
            {
                bandPeaks[i] = 0.02f;
            }

            double sum = 0;
            for (var i = 0; i < LongFftLength; i++)
            {
                var a = 2 * Math.PI * i / (LongFftLength - 1);
                longWindow[i] = (float)(0.42 - (0.5 * Math.Cos(a)) + (0.08 * Math.Cos(2 * a)));
                sum += longWindow[i];
            }

            longWindowSum = (float)sum;
        }

        public bool IsRunning
        {
            get { return capture != null; }
        }

        private readonly object captureLock = new object();
        private MMDeviceEnumerator notifyEnumerator;
        private DefaultDeviceWatcher deviceWatcher;
        private System.Threading.Timer restartTimer;
        private bool running;

        private sealed class DefaultDeviceWatcher : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
        {
            private readonly Action changed;

            public DefaultDeviceWatcher(Action changed)
            {
                this.changed = changed;
            }

            public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }

            public void OnDeviceAdded(string pwstrDeviceId) { }

            public void OnDeviceRemoved(string deviceId) { }

            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
            {
                if (flow == DataFlow.Render)
                {
                    changed();
                }
            }

            public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
        }

        public void Start()
        {
            Stop();
            running = true;
            if (!timerRaised)
            {
                // Lets the capture loop wake every few ms instead of every ~15 ms.
                timeBeginPeriod(1);
                timerRaised = true;
            }

            // Follow the Windows output device: when it changes, listen to the new one.
            try
            {
                notifyEnumerator = new MMDeviceEnumerator();
                deviceWatcher = new DefaultDeviceWatcher(ScheduleRestart);
                notifyEnumerator.RegisterEndpointNotificationCallback(deviceWatcher);
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Visualizer] Could not watch for output device changes.");
            }

            StartCapture();
        }

        private void ScheduleRestart()
        {
            // Called on a COM thread; debounce (Windows fires once per role) and restart off it.
            lock (captureLock)
            {
                if (!running)
                {
                    return;
                }

                if (restartTimer == null)
                {
                    restartTimer = new System.Threading.Timer(_ =>
                    {
                        lock (captureLock)
                        {
                            if (!running)
                            {
                                return;
                            }

                            logger?.Info("[AnikiHelper][Visualizer] Output device changed, switching capture.");
                            StopCapture();
                            StartCapture();
                        }
                    }, null, 300, System.Threading.Timeout.Infinite);
                }
                else
                {
                    restartTimer.Change(300, System.Threading.Timeout.Infinite);
                }
            }
        }

        private void StartCapture()
        {
            try
            {
                captureDevice = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                TrackVolume(captureDevice);
                capture = new LowLatencyLoopbackCapture(captureDevice);
                sampleRate = capture.WaveFormat.SampleRate;
                SetupBassFilter(150, sampleRate);
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += (s, e) =>
                {
                    if (e.Exception != null)
                    {
                        logger?.Warn(e.Exception, "[AnikiHelper][Visualizer] Audio capture stopped.");

                        // Usually the device went away (unplugged / switched): pick up the new default.
                        ScheduleRestart();
                    }
                };
                capture.StartRecording();
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Visualizer] Could not listen to the PC's audio.");
                capture = null;
                UntrackVolume();
            }
        }

        private void SetupBassFilter(double cutoff, int rate)
        {
            var w0 = 2 * Math.PI * cutoff / rate;
            var cos = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * 0.7071);
            var a0 = 1 + alpha;
            b0 = ((1 - cos) / 2) / a0;
            b1 = (1 - cos) / a0;
            b2 = ((1 - cos) / 2) / a0;
            a1 = (-2 * cos) / a0;
            a2 = (1 - alpha) / a0;
            x1 = x2 = y1 = y2 = 0;
        }

        public void Stop()
        {
            lock (captureLock)
            {
                running = false;
                restartTimer?.Dispose();
                restartTimer = null;
            }

            try
            {
                if (notifyEnumerator != null && deviceWatcher != null)
                {
                    notifyEnumerator.UnregisterEndpointNotificationCallback(deviceWatcher);
                }

                (notifyEnumerator as IDisposable)?.Dispose();
            }
            catch
            {
            }

            notifyEnumerator = null;
            deviceWatcher = null;

            if (timerRaised)
            {
                timeEndPeriod(1);
                timerRaised = false;
            }

            StopCapture();
        }

        private void StopCapture()
        {
            var current = capture;
            capture = null;
            UntrackVolume();
            if (current == null)
            {
                return;
            }

            try
            {
                current.DataAvailable -= OnDataAvailable;
                current.StopRecording();
                current.Dispose();
            }
            catch
            {
            }
        }

        private void OnDataAvailable(object sender, WaveInEventArgs e)
        {
            // Audio thread first: the sound arrives as quickly as possible.
            if (!captureThreadBoosted)
            {
                captureThreadBoosted = true;
                try { System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Highest; } catch { }
            }

            var source = sender as WasapiCapture;
            if (source == null || e.BytesRecorded <= 0)
            {
                return;
            }

            var format = source.WaveFormat;
            var channels = Math.Max(1, format.Channels);
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                          (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
            var bytesPerSample = format.BitsPerSample / 8;
            var frameBytes = bytesPerSample * channels;
            if (frameBytes <= 0)
            {
                return;
            }

            for (var offset = 0; offset + frameBytes <= e.BytesRecorded; offset += frameBytes)
            {
                float mono = 0;
                for (var c = 0; c < channels; c++)
                {
                    var position = offset + (c * bytesPerSample);
                    if (isFloat)
                    {
                        mono += BitConverter.ToSingle(e.Buffer, position);
                    }
                    else if (bytesPerSample == 2)
                    {
                        mono += BitConverter.ToInt16(e.Buffer, position) / 32768f;
                    }
                }

                var sample = mono / channels * inputGain;
                ring[ringPosition] = sample;
                ringPosition = (ringPosition + 1) % FftLength;
                samplesSinceFft++;

                longRing[longPosition] = sample;
                longPosition = (longPosition + 1) % LongFftLength;
                if (++samplesSinceLongFft >= Math.Max(1, sampleRate / 50))
                {
                    samplesSinceLongFft = 0;
                    RunLongFft();
                }

                var low = (b0 * sample) + (b1 * x1) + (b2 * x2) - (a1 * y1) - (a2 * y2);
                x2 = x1; x1 = sample; y2 = y1; y1 = low;
                var square = low * low;
                bassSquareSum += square - bassSquares[bassIndex];
                bassSquares[bassIndex] = square;
                bassIndex = (bassIndex + 1) % RmsWindow;
            }

            var rms = (float)Math.Sqrt(Math.Max(0, bassSquareSum) / RmsWindow);
            var level = (float)Math.Max(0, (20 * Math.Log10(rms + 1e-7) + 60) / 50);
            timeBassPeak = Math.Max(level, timeBassPeak * 0.997f);
            lock (sync)
            {
                latestTimeBass = Math.Min(1f, level / Math.Max(0.3f, timeBassPeak));
                lastDataUtc = DateTime.UtcNow;
            }

            if (samplesSinceFft >= 128)
            {
                samplesSinceFft = 0;
                RunFft();
            }
        }

        // 50 times a second, like Unity's FixedUpdate calling GetSpectrumData.
        private void RunLongFft()
        {
            for (var i = 0; i < LongFftLength; i++)
            {
                longFft[i].X = longRing[(longPosition + i) % LongFftLength] * longWindow[i];
                longFft[i].Y = 0;
            }

            // NAudio's forward FFT divides by the length; undo that and divide by the window sum
            // instead, so a sine of amplitude A reads about A / 2 (as in Unity).
            FastFourierTransform.FFT(true, LongFftPower, longFft);
            var scale = LongFftLength / longWindowSum;
            lock (sync)
            {
                for (var i = 0; i < AudioFrame.SpectrumBins; i++)
                {
                    latestSpectrum[i] = (float)Math.Sqrt((longFft[i].X * longFft[i].X) + (longFft[i].Y * longFft[i].Y)) * scale;
                }
            }
        }

        private void RunFft()
        {
            for (var i = 0; i < FftLength; i++)
            {
                fft[i].X = ring[(ringPosition + i) % FftLength] * window[i];
                fft[i].Y = 0;
            }

            FastFourierTransform.FFT(true, FftPower, fft);

            var binHz = (float)sampleRate / FftLength;
            var ratio = Math.Log(MaxFrequency / MinFrequency);
            float flux = 0;
            float levelSum = 0;
            for (var b = 0; b < AudioFrame.BandCount; b++)
            {
                var lowHz = MinFrequency * (float)Math.Exp(ratio * b / AudioFrame.BandCount);
                var highHz = MinFrequency * (float)Math.Exp(ratio * (b + 1) / AudioFrame.BandCount);
                var lowBin = Math.Max(1, (int)(lowHz / binHz));
                var highBin = Math.Min(FftLength / 2 - 1, Math.Max(lowBin, (int)(highHz / binHz)));
                float magnitude;
                if (highBin - lowBin < 2)
                {
                    // Narrower than the FFT resolution (low end): interpolate at the band's centre
                    // so neighbouring bands differ instead of repeating the same bin.
                    var centre = (float)Math.Sqrt(lowHz * highHz) / binHz;
                    var i0 = Math.Max(1, Math.Min(FftLength / 2 - 2, (int)centre));
                    var t = Math.Max(0f, Math.Min(1f, centre - i0));
                    var m0 = (float)Math.Sqrt((fft[i0].X * fft[i0].X) + (fft[i0].Y * fft[i0].Y));
                    var m1 = (float)Math.Sqrt((fft[i0 + 1].X * fft[i0 + 1].X) + (fft[i0 + 1].Y * fft[i0 + 1].Y));
                    magnitude = m0 + ((m1 - m0) * t);
                }
                else
                {
                    float sum = 0;
                    for (var i = lowBin; i <= highBin; i++)
                    {
                        sum += (float)Math.Sqrt((fft[i].X * fft[i].X) + (fft[i].Y * fft[i].Y));
                    }

                    magnitude = sum / (highBin - lowBin + 1);
                }
                // Compress the range so quiet and loud parts both show movement.
                var level = (float)Math.Max(0, (20 * Math.Log10(magnitude + 1e-7) + 80) / 65);
                if (b < 100)
                {
                    levelSum += level;
                }

                // Each band tracks its own quiet floor and loud peak, and shows where it sits between
                // them. Vocals, synths and effects then move as much as drums do, instead of
                // hovering near the top because they are never as loud as the kick.
                bandPeaks[b] = Math.Max(level, bandPeaks[b] - ((bandPeaks[b] - bandFloors[b]) * 0.0012f));
                bandFloors[b] = level < bandFloors[b] ? level : bandFloors[b] + ((level - bandFloors[b]) * 0.0015f);
                var range = Math.Max(0.10f, bandPeaks[b] - bandFloors[b]);
                var contrast = Math.Max(0f, Math.Min(1f, (level - bandFloors[b]) / range));
                var absolute = Math.Min(1f, level / Math.Max(0.3f, bandPeaks[b]));

                // A band getting louder right now (a syllable, a note, a hit) gets an extra kick.
                var rise = Math.Max(0f, level - previousLevels[b]);
                previousLevels[b] = level;
                if (b >= 20)
                {
                    flux += rise;
                }

                rawBands[b] = Math.Min(1f, (contrast * 0.7f) + (absolute * absolute * 0.3f) + (rise / range * 0.9f));
            }

            onsetPeak = Math.Max(flux, onsetPeak * 0.997f);
            var onset = Math.Min(1f, flux / Math.Max(0.04f, onsetPeak));

            lock (sync)
            {
                latestOnset = onset;
                latestMeanLevel = levelSum / 100f;
                Array.Copy(rawBands, latestBands, rawBands.Length);
                lastDataUtc = DateTime.UtcNow;
            }
        }

        /// <summary>Called once per drawn frame; smooths the latest analysis into <paramref name="frame"/>.</summary>
        public void Sample(AudioFrame frame, double deltaSeconds)
        {
            var silent = (DateTime.UtcNow - lastDataUtc).TotalMilliseconds > 150;
            lock (sync)
            {
                for (var i = 0; i < AudioFrame.BandCount; i++)
                {
                    var target = silent ? 0f : latestBands[i];
                    // Fast attack, slower release.
                    // Jump straight up to a new peak; ease only on the way down.
                    if (target >= smoothBands[i])
                    {
                        smoothBands[i] = target;
                    }
                    else
                    {
                        smoothBands[i] += (float)((target - smoothBands[i]) * (1 - Math.Exp(-14.0 * deltaSeconds)));
                    }
                }
            }

            Array.Copy(smoothBands, frame.Bands, smoothBands.Length);
            lock (sync)
            {
                if (silent)
                {
                    Array.Clear(frame.Spectrum, 0, frame.Spectrum.Length);
                }
                else
                {
                    Array.Copy(latestSpectrum, frame.Spectrum, latestSpectrum.Length);
                }

                frame.SpectrumBinHz = (float)sampleRate / LongFftLength;
            }

            float timeBass;
            lock (sync)
            {
                timeBass = silent ? 0f : latestTimeBass;
            }

            if (timeBass >= smoothTimeBass)
            {
                smoothTimeBass = timeBass;
            }
            else
            {
                smoothTimeBass += (float)((timeBass - smoothTimeBass) * (1 - Math.Exp(-16.0 * deltaSeconds)));
            }

            frame.Bass = Math.Max(smoothTimeBass, Average(frame.Bands, 0, 16) * 0.8f);
            frame.Mid = Average(frame.Bands, 16, 68);
            frame.Treble = Average(frame.Bands, 68, AudioFrame.BandCount);
            frame.Vocal = Average(frame.Bands, 36, 88);
            float onsetTarget;
            lock (sync)
            {
                onsetTarget = latestOnset;
            }

            smoothOnset = onsetTarget >= smoothOnset ? onsetTarget : smoothOnset + (float)((onsetTarget - smoothOnset) * (1 - Math.Exp(-10.0 * deltaSeconds)));
            frame.Onset = smoothOnset;
            frame.Energy = (frame.Bass * 0.5f) + (frame.Mid * 0.35f) + (frame.Treble * 0.15f);

            bassAverage += (float)((frame.Bass - bassAverage) * (1 - Math.Exp(-1.5 * deltaSeconds)));
            var now = DateTime.UtcNow;
            if (frame.Bass > 0.3f && frame.Bass > bassAverage * 1.25f && (now - lastBeatUtc).TotalMilliseconds > 180)
            {
                beat = 1f;
                lastBeatUtc = now;
            }

            beat *= (float)Math.Exp(-6 * deltaSeconds);
            frame.Beat = beat;

            float meanLevel;
            lock (sync)
            {
                meanLevel = silent ? 0f : latestMeanLevel;
            }

            smoothMeanLevel += (float)((meanLevel - smoothMeanLevel) * (1 - Math.Exp(-6.0 * deltaSeconds)));

            // Loudness (peaks): the overall level (output volume already compensated) against a
            // fixed reference for loud music.
            fixedReference = Math.Max(0.48f, Math.Max(smoothMeanLevel, fixedReference - (float)(deltaSeconds * 0.1 / 60)));
            var loudness = Math.Max(0f, Math.Min(1f, 1 - ((fixedReference - smoothMeanLevel) / 0.2f)));
            smoothLoudness += (float)((loudness - smoothLoudness) * (1 - Math.Exp(-(loudness > smoothLoudness ? 10.0 : 2.5) * deltaSeconds)));
            frame.Loudness = smoothLoudness;

            // Colour loudness: against the loudest level heard recently instead (jumps up at once,
            // eases down ~4 dB a minute), so it fits whatever level the music really arrives at
            // (Spotify's volume normalization lowers loud songs by ~6 dB).
            loudReference = Math.Max(LoudFloor, Math.Max(smoothMeanLevel, loudReference - (float)(deltaSeconds * 0.06 / 60)));
            var colourLoudness = Math.Max(0f, Math.Min(1f, 1 - ((loudReference - smoothMeanLevel) / 0.12f)));
            smoothColourLoudness += (float)((colourLoudness - smoothColourLoudness) * (1 - Math.Exp(-(colourLoudness > smoothColourLoudness ? 16.0 : 5.0) * deltaSeconds)));
            frame.ColourLoudness = smoothColourLoudness;
            if ((DateTime.UtcNow - lastLoudLogUtc).TotalSeconds >= 5 && !silent)
            {
                lastLoudLogUtc = DateTime.UtcNow;
                logger?.Info($"[AnikiHelper][Visualizer] Level {smoothMeanLevel:0.000} ref {loudReference:0.000} loudness {smoothLoudness:0.00} colour {smoothColourLoudness:0.00} bass {frame.Bass:0.00} mid {frame.Mid:0.00}");
            }
        }

        private static float Average(float[] values, int from, int to)
        {
            float sum = 0;
            for (var i = from; i < to; i++)
            {
                sum += values[i];
            }

            return sum / Math.Max(1, to - from);
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
