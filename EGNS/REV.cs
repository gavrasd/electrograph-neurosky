using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;
using MathNet.Numerics.IntegralTransforms;
using OpenCvSharp;
using OpenCvSharp.Extensions;

namespace EGNS
{
    public partial class REV : Form
    {
        private const int SamplingRate = 512;
        private const int WindowSize = SamplingRate;
        private const int SegmentDuration = 60;
        private const int SamplesPerSegment = SamplingRate * SegmentDuration;
        private const int Batch = 16;
        private const int ESenseMaximum = 100;
        private const int MaxArtifactStrength = 255;
        private const int SpectrogramLength = 1920;
        private const int MaxFrequency = 48;
        private const int MinFrequency = 1;
        private const double MinDecibel = -60.0;
        private const double MaxDecibel = 20.0;
        private const int LayoutRightMargin = 12;
        private const int LayoutColumnGap = 6;
        private const int LayoutTrackHeight = 28;
        private const int LayoutControlBottomMargin = 12;
        private const int PreferredMultimodalWidth = 478;
        private const int MinimumMultimodalWidth = 240;
        private const int ReferenceClientWidth = 1896;
        private const double VideoHeightRatio = 242.0 / 929.0;
        private const int StatisticsVisibleSeconds = 10;
        private const int StatisticsSelectorHeight = 36;
        private const int StatisticsChartPreferredHeight = 210;
        private const int StatisticsGap = 6;
        private const float ChartPlotLeftPercent = 9.5f;
        private const float ChartPlotWidthPercent = 87.1428571f;
        private const float ChartPlotTopPercent = 5.0f;
        private const float ChartPlotHeightPercent = 58.0f;
        private static readonly int[] HeatmapFrequencyTicks = { 1, 4, 8, 13, 30, 40 };
        private static readonly int[] HeatmapTimeTicks = { 0, 10, 20, 30, 40, 50, 60 };
        private static readonly double[] HannWindow = CreateHann(WindowSize);
        private static readonly double HannCoherentGain = HannWindow.Average();
        private static readonly Color StatisticsDarkColor = Color.FromArgb(11, 12, 25);
        private static readonly Color StatisticsGridColor = Color.FromArgb(226, 226, 226);
        private volatile bool Run;
        private volatile bool closing;
        private volatile bool UnitConversion;
        private volatile int FeatureMode;
        private volatile int HeatmapWidth = 10;
        private volatile int HeatmapHeight = 10;
        private int SampleIndex;
        private int SegmentIndex;
        private int ProcessGeneration;
        private Dictionary<int, List<int>> Sample = new Dictionary<int, List<int>>();
        private List<SenseSnapshot> SenseSnapshots = new List<SenseSnapshot>();
        private readonly List<RmsPoint> RawRmsPoints = new List<RmsPoint>(SegmentDuration);
        private readonly ManualResetEventSlim Pause = new ManualResetEventSlim(true);
        private readonly object VideoLock = new object();
        private readonly object ErrorLock = new object();
        private readonly HashSet<string> ReportedErrors = new HashSet<string>();
        private Thread thProcess;
        private VideoCapture Cap;
        private bool stopAtEnd;
        private bool seeking;
        private Color stopColor;
        private readonly List<StripLine> artifactMarkers = new List<StripLine>();
        private bool artifactMarkersEnabled = false;
        private readonly Guna.UI2.WinForms.Guna2ToggleSwitch tglArtifact;
        private Recording recording;
        private List<ArtifactEvent> derivedEvents;
        private List<ArtifactEvent> selectedEvents = new List<ArtifactEvent>();
        private Guna.UI2.WinForms.Guna2ComboBox cmbEvents;
        private Label lblEvents;
        private Button btnExport;

        public string Samples { get; set; }

        public string Video { get; set; }

        internal sealed class Input : IDisposable
        {
            internal Recording Record;
            internal List<ArtifactEvent> Events;
            internal Dictionary<int, List<int>> Segments = new Dictionary<int, List<int>>();
            internal List<SenseSnapshot> Senses = new List<SenseSnapshot>();
            internal VideoCapture Capture;
            internal Bitmap Frame;
            internal Exception VideoError;

            public void Dispose()
            {
                Interlocked.Exchange(ref Capture, null)?.Dispose();
                Interlocked.Exchange(ref Frame, null)?.Dispose();
            }
        }

        internal struct SenseSnapshot
        {
            public int SampleIndex;
            public int Attention;
            public int Meditation;
        }

        private struct RmsPoint
        {
            public int Second;
            public double Rms;
        }

        private sealed class ProcessingContext
        {
            public readonly double[] SlidingWindow = new double[WindowSize];
            public readonly Complex[] FourierBuffer = new Complex[WindowSize];
            public readonly double[] Magnitude = new double[WindowSize / 2];
            public readonly double[][] Spectrogram = new double[SpectrogramLength][];
            public int SlidingWindowHead;
            public int SlidingWindowCount;
            public int SpectrogramHead;
            public int SpectrogramCount;
            public int HeatmapCounter;
            public int SegmentStart;
            public int SenseCursor;
            public List<ArtifactEvent> Events;
            public int EventCursor;
            public int LastEvent = -SamplingRate;
            public int Attention;
            public int Meditation;
            public int Artifact;
        }

        private sealed class BatchResult
        {
            public double[] RawTimes;
            public double[] RawValues;
            public int RawCount;
            public int EndIndex;
            public bool HasRms;
            public double RmsTime;
            public double Rms;
            public bool HasSpectrum;
            public double SpectrumTime;
            public double Delta;
            public double Theta;
            public double AlphaLow;
            public double AlphaHigh;
            public double BetaLow;
            public double BetaHigh;
            public double GammaLow;
            public double GammaHigh;
            public bool HasSense;
            public int Attention;
            public int Meditation;
            public int Artifact;
            public List<double> ArtifactMarkerTimes;
            public Bitmap Heatmap;
        }

        public REV(string Samples, string Video)
        {
            InitializeComponent();
            tglArtifact = ArtifactToggle.Configure(btnArtifact, prgArtifact, artifactMarkersEnabled, ArtifactToggle_CheckedChanged);
            SetupEvents();
            ChartHelper.ConfigureSenseLabels(lblAttention, lblMeditation);
            this.Samples = Samples;
            this.Video = Video;
        }

        internal void Init(Input data)
        {
            recording = data.Record;
            derivedEvents = data.Events;
            Sample = data.Segments;
            SenseSnapshots = data.Senses;
            ChartHelper.ConfigureSenseBars(prgAttention, prgMeditation, prgArtifact, ESenseMaximum, MaxArtifactStrength);
            LoadEventModes();
            cmbSegment.SelectedIndexChanged -= cmbSegment_SelectedIndexChanged;
            cmbSegment.Items.Clear();
            cmbUnit.SelectedIndex = 1;
            UnitConversion = true;
            cmbFeature.SelectedIndexChanged -= cmbFeature_SelectedIndexChanged;
            cmbFeature.SelectedIndex = 0;
            FeatureMode = 0;
            cmbFeature.SelectedIndexChanged += cmbFeature_SelectedIndexChanged;
            trkSignal.Minimum = 0;
            trkSignal.Maximum = SegmentDuration;
            foreach (var k in Sample.Keys.OrderBy(x => x))
            {
                cmbSegment.Items.Add($"{k + 1}");
            }

            if (cmbSegment.Items.Count > 0)
            {
                cmbSegment.SelectedIndex = 0;
            }

            cmbSegment.SelectedIndexChanged += cmbSegment_SelectedIndexChanged;
            foreach (var chart in new[]
            {
                chtRaw,
                chtDelta,
                chtTheta,
                chtAlpha,
                chtBeta,
                chtGamma
            })
            {
                FixGraph(chart);
                foreach (var s in chart.Series)
                {
                    s.Points.Clear();
                }
            }

            SetupRmsChart();
            SetupRmsSelector();
            BindZoom();
            UpdateAxisTitles();
            SetBackground(BackColor);
            chtRaw.Series[0].ChartType = SeriesChartType.FastLine;
            chtRaw.Series[0].MarkerStyle = MarkerStyle.None;
            chtRaw.AntiAliasing = AntiAliasingStyles.None;
            btnStart.Text = "▶";
            btnStart.FillColor = Color.FromArgb(11, 12, 25);
            btnStart.Enabled = Sample.Count > 0;
            stopAtEnd = false;
            stopColor = btnStop.FillColor;
            btnStop.Click -= btnStop_Click;
            btnStop.Click += btnStop_Click;
            UpdateStopButton();
            SetElapsedTime(0, 0.0);
            ShowSense(0, 0);
            UpdateHeatmapSize();
            picHeatmap.SizeChanged += picHeatmap_SizeChanged;
            Cap = Interlocked.Exchange(ref data.Capture, null);
            picVideo.Image = Interlocked.Exchange(ref data.Frame, null);
            trkSignal.MouseDown += trkSignal_MouseDown;
            LayoutView();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (e.Cancel || closing)
                return;
            closing = true;
            StopProcessing();
            lock (VideoLock)
            {
                try
                {
                    Cap?.Release();
                    Cap?.Dispose();
                    Cap = null;
                }
                catch (Exception ex)
                {
                    ReportError("Failed to release the video resources.", ex);
                }
            }

            if (picVideo != null && picVideo.Image != null)
            {
                Image img = picVideo.Image;
                picVideo.Image = null;
                img.Dispose();
            }

            if (picHeatmap != null && picHeatmap.Image != null)
            {
                Image img = picHeatmap.Image;
                picHeatmap.Image = null;
                img.Dispose();
            }

            picHeatmap.SizeChanged -= picHeatmap_SizeChanged;
            UnbindZoom();
            Pause.Dispose();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (!IsHandleCreated || IsDisposed || Disposing)
            {
                return;
            }

            LayoutView();
        }

        internal static Input Read(string samples, string video, Action<string> report, CancellationToken token)
        {
            Input data = new Input();
            try
            {
                report("Reading recording…");
                data.Record = Recording.Read(samples, token);
                report("Analyzing recording…");
                data.Events = data.Record.Detect(token);
                report("Preparing workspace…");
                for (int start = 0, segment = 0; start < data.Record.Raw.Count; start += SamplesPerSegment, segment++)
                {
                    token.ThrowIfCancellationRequested();
                    data.Segments[segment] = data.Record.Raw.GetRange(start, Math.Min(SamplesPerSegment, data.Record.Raw.Count - start));
                }

                foreach (Sense sense in data.Record.Senses)
                {
                    token.ThrowIfCancellationRequested();
                    data.Senses.Add(new SenseSnapshot { SampleIndex = sense.Index, Attention = sense.Attention, Meditation = sense.Meditation });
                }

                if (!string.IsNullOrWhiteSpace(video))
                {
                    report("Preparing video…");
                    ReadVideo(data, video, token);
                }

                token.ThrowIfCancellationRequested();
                return data;
            }
            catch
            {
                data.Dispose();
                throw;
            }
        }

        private void SetupEvents()
        {
            pnlControl.Height = 254;
            cmbEvents = new Guna.UI2.WinForms.Guna2ComboBox
            {
                Name = "cmbEvents",
                BackColor = Color.Transparent,
                BorderColor = Color.FromArgb(81, 88, 164),
                BorderRadius = 6,
                BorderThickness = 2,
                DrawMode = DrawMode.OwnerDrawFixed,
                DropDownStyle = ComboBoxStyle.DropDownList,
                FillColor = Color.FromArgb(11, 12, 25),
                FocusedColor = Color.FromArgb(111, 118, 184),
                Font = new Font("Tahoma", 8.25F, FontStyle.Bold, GraphicsUnit.Point, 238),
                ForeColor = Color.White,
                ItemHeight = 30,
                Left = 8,
                Top = 147,
                Width = 326,
                Height = 36,
                TextAlign = HorizontalAlignment.Center,
                AccessibleName = "Artifact event source"
            };
            cmbEvents.FocusedState.BorderColor = Color.FromArgb(111, 118, 184);
            lblEvents = new Label
            {
                Name = "lblEvents",
                Left = 8,
                Top = 195,
                Width = 230,
                Height = 46,
                Font = new Font("Tahoma", 9F),
                ForeColor = Color.FromArgb(11, 12, 25)
            };
            btnExport = new Button
            {
                Name = "btnExport",
                Text = "Export CSV",
                Left = 244,
                Top = 199,
                Width = 90,
                Height = 30,
                Font = new Font("Tahoma", 9F),
                UseVisualStyleBackColor = true
            };
            btnExport.Click += ExportEvents;
            pnlControl.Controls.Add(cmbEvents);
            pnlControl.Controls.Add(lblEvents);
            pnlControl.Controls.Add(btnExport);
        }

        private void LoadEventModes()
        {
            cmbEvents.Items.Add("Event Source: Revision Algorithm");
            if (recording.Exact)
            {
                cmbEvents.Items.Add("Event Source: Data Acquisition Records");
                cmbEvents.Items.Add("Event Source: 0x16 NeuroSky Blink Strength");
            }
            else
            {
                cmbEvents.Items.Add("Event Source: TW1SEC Legacy");
            }

            cmbEvents.SelectedIndex = 0;
            SelectEvents();
            tglArtifact.Checked = true;
            cmbEvents.SelectedIndexChanged += EventModeChanged;
        }

        private void EventModeChanged(object sender, EventArgs e)
        {
            bool playing = HasActiveWorker() && Pause.IsSet;
            StopProcessing();
            SelectEvents();
            SampleIndex = 0;
            ClearGraph();
            SetElapsedTime(SegmentIndex, 0.0);
            trkSignal.Value = 0;
            ShowSense(SegmentIndex, 0);
            SyncVideoToTime(SegmentIndex * SegmentDuration, ProcessGeneration);
            btnStart.Text = "▶";
            btnStart.FillColor = Color.FromArgb(11, 12, 25);
            if (playing)
            {
                StartProcessing(false);
                btnStart.Text = "❚❚";
                btnStart.FillColor = Color.FromArgb(81, 88, 164);
            }
        }

        private void SelectEvents()
        {
            if (cmbEvents.SelectedIndex == 0)
                selectedEvents = derivedEvents;
            else if (!recording.Exact)
                selectedEvents = recording.Events;
            else
                selectedEvents = recording.Events.Where(x => x.Source == (cmbEvents.SelectedIndex == 1 ? EventSource.Software : EventSource.Device)).ToList();
            string detail = cmbEvents.SelectedIndex == 0 ? (recording.KnownSignal == recording.Raw.Count ? "Recorded signal quality applied" : "Unknown quality assumed good") : !recording.Exact ? "Original event times unavailable" : cmbEvents.SelectedIndex == 2 ? "Device receipt time, sample aligned" : "Detector decision time";
            if (recording.Exact && !recording.Complete)
                detail = "Recovered file: recording incomplete";
            lblEvents.Text = selectedEvents.Count.ToString(CultureInfo.InvariantCulture) + " events found\n" + detail;
        }

        private void ExportEvents(object sender, EventArgs e)
        {
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Export selected event list";
                dialog.Filter = "CSV files (*.csv)|*.csv";
                dialog.DefaultExt = "csv";
                dialog.FileName = Path.GetFileNameWithoutExtension(Samples) + (cmbEvents.SelectedIndex == 0 ? "_revision" : "_recorded") + "_events.csv";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;
                try
                {
                    Recording.Export(dialog.FileName, selectedEvents);
                }
                catch (Exception ex)
                {
                    ReportError("The event list could not be exported.", ex);
                }
            }
        }

        private void btnArtifact_Click(object sender, EventArgs e)
        {
            tglArtifact.Checked = !tglArtifact.Checked;
        }

        private void ArtifactToggle_CheckedChanged(object sender, EventArgs e)
        {
            artifactMarkersEnabled = tglArtifact.Checked;
            ChartHelper.SetArtifactMarkersVisible(chtRaw, artifactMarkers, artifactMarkersEnabled);
        }

        private void btnStart_Click(object sender, EventArgs e)
        {
            if (!HasActiveWorker())
            {
                if (!Sample.ContainsKey(SegmentIndex))
                {
                    ReportError("The selected segment is unavailable.", new InvalidOperationException("The sample segment is missing."));
                    return;
                }

                SetBackground(Color.White);
                StartProcessing(false);
                btnStart.Text = "❚❚";
                btnStart.FillColor = Color.FromArgb(81, 88, 164);
                return;
            }

            if (Pause.IsSet)
            {
                Pause.Reset();
                SetBackground(BackColor);
                btnStart.Text = "▶";
                btnStart.FillColor = Color.FromArgb(11, 12, 25);
            }
            else
            {
                Pause.Set();
                SetBackground(Color.White);
                btnStart.Text = "❚❚";
                btnStart.FillColor = Color.FromArgb(81, 88, 164);
            }
        }

        private void btnStop_Click(object sender, EventArgs e)
        {
            stopAtEnd = !stopAtEnd;
            UpdateStopButton();
            btnStop.Focus();
        }

        private void UpdateStopButton()
        {
            if (btnStop == null || btnStop.IsDisposed)
            {
                return;
            }

            btnStop.FillColor = stopAtEnd ? Color.FromArgb(81, 88, 164) : stopColor;
        }

        private void cmbSegment_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (cmbSegment.SelectedIndex < 0)
            {
                return;
            }

            StopProcessing();
            SegmentIndex = cmbSegment.SelectedIndex;
            SampleIndex = 0;
            ClearGraph();
            SetElapsedTime(SegmentIndex, 0.0);
            trkSignal.Value = 0;
            SetBackground(Color.White);
            StartProcessing(false);
            SyncVideoToTime(SegmentIndex * SegmentDuration, ProcessGeneration);
            btnStart.Text = "❚❚";
            btnStart.FillColor = Color.FromArgb(81, 88, 164);
            btnStart.Focus();
        }

        private void trkSignal_MouseDown(object sender, MouseEventArgs e)
        {
            seeking = true;
            Pause.Reset();
        }

        private void trkSignal_MouseUp(object sender, MouseEventArgs e)
        {
            bool wasActive = HasActiveWorker();
            StopProcessing();
            int requestedTrackValue = trkSignal.Value;
            seeking = false;
            SampleIndex = SeekIndex(requestedTrackValue);
            SetTrack(SampleIndex);
            ClearGraph();
            ShowSense(SegmentIndex, SampleIndex);
            double sec = SampleIndex / (double)SamplingRate;
            if (wasActive)
            {
                SetBackground(Color.White);
                StartProcessing(false);
                btnStart.Text = "❚❚";
                btnStart.FillColor = Color.FromArgb(81, 88, 164);
                SyncVideoToTime(SegmentIndex * SegmentDuration + sec, ProcessGeneration);
            }
            else
            {
                SyncVideoToTime(SegmentIndex * SegmentDuration + sec, -1);
            }

            SetElapsedTime(SegmentIndex, sec);
            btnStart.Focus();
        }

        private void SetTrack(int sampleIndex)
        {
            if (trkSignal == null || trkSignal.IsDisposed)
            {
                return;
            }

            int clampedSampleIndex = ClampIndex(sampleIndex);
            int wholeSecond = clampedSampleIndex / SamplingRate;
            if (clampedSampleIndex >= SamplesPerSegment)
            {
                wholeSecond = SegmentDuration;
            }

            int value = Math.Max(trkSignal.Minimum, Math.Min(trkSignal.Maximum, wholeSecond));
            if (trkSignal.Value != value)
            {
                trkSignal.Value = value;
            }
        }

        private int ClampIndex(int requestedSampleIndex)
        {
            int maximum = SamplesPerSegment;
            List<int> data;
            if (Sample.TryGetValue(SegmentIndex, out data))
            {
                maximum = Math.Min(maximum, data.Count);
            }

            return Math.Max(0, Math.Min(maximum, requestedSampleIndex));
        }

        private int SeekIndex(int trackSecond)
        {
            int wholeSecond = Math.Max(0, Math.Min(SegmentDuration, trackSecond));
            List<int> data;
            if (Sample.TryGetValue(SegmentIndex, out data))
            {
                int maximumWholeSecond = Math.Min(SegmentDuration, Math.Max(0, data.Count / SamplingRate));
                wholeSecond = Math.Min(wholeSecond, maximumWholeSecond);
            }

            return ClampIndex(wholeSecond * SamplingRate);
        }

        private bool HasActiveWorker()
        {
            Thread worker = thProcess;
            return Run && worker != null && worker.IsAlive;
        }

        private void StartProcessing(bool startPaused)
        {
            if (!Sample.ContainsKey(SegmentIndex))
            {
                return;
            }

            int generation = Interlocked.Increment(ref ProcessGeneration);
            int segmentIndex = SegmentIndex;
            int sampleIndex = SampleIndex;
            bool unitConversion = UnitConversion;
            bool powerMode = FeatureMode == 1;
            ProcessingContext context = new ProcessingContext();
            context.SegmentStart = segmentIndex * SamplesPerSegment;
            PrimeContext(Sample[segmentIndex], sampleIndex, unitConversion, context);
            InitSense(context, context.SegmentStart + sampleIndex);
            SetSenseBars(context.Attention, context.Meditation, context.Artifact);
            Run = true;
            if (startPaused)
            {
                Pause.Reset();
            }
            else
            {
                Pause.Set();
            }

            Thread worker = new Thread(() => Process(generation, segmentIndex, sampleIndex, unitConversion, powerMode, context));
            worker.IsBackground = true;
            worker.Name = "REV";
            thProcess = worker;
            worker.Start();
        }

        private void StopProcessing()
        {
            Run = false;
            Pause.Set();
            Interlocked.Increment(ref ProcessGeneration);
            Thread worker = thProcess;
            if (worker != null && worker != Thread.CurrentThread && worker.IsAlive)
            {
                try
                {
                    worker.Join(1500);
                }
                catch (ThreadStateException ex)
                {
                    ReportError("Failed to stop the processing thread.", ex);
                }
            }

            if (ReferenceEquals(thProcess, worker) && (worker == null || !worker.IsAlive))
            {
                thProcess = null;
            }
        }

        private bool IsCurrent(int generation)
        {
            return Run && generation == Volatile.Read(ref ProcessGeneration) && !IsDisposed && !Disposing;
        }

        private void Process(int generation, int segmentIndex, int startSampleIndex, bool unitConversion, bool powerMode, ProcessingContext context)
        {
            try
            {
                List<int> data;
                if (!Sample.TryGetValue(segmentIndex, out data))
                {
                    throw new KeyNotFoundException("The selected sample segment could not be found.");
                }

                int sampleIndex = Math.Max(0, Math.Min(startSampleIndex, data.Count));
                double lastVideoSync = -1;
                double batchDurationMs = Batch * 1000.0 / SamplingRate;
                Stopwatch cycle = new Stopwatch();
                while (IsCurrent(generation) && sampleIndex < data.Count)
                {
                    Pause.Wait();
                    if (!IsCurrent(generation))
                    {
                        break;
                    }

                    cycle.Restart();
                    int count = Math.Min(Batch, data.Count - sampleIndex);
                    BatchResult result = CalculateBatch(data, sampleIndex, count, unitConversion, powerMode, context);
                    sampleIndex += count;
                    result.EndIndex = sampleIndex;
                    if (!IsCurrent(generation))
                    {
                        result.Heatmap?.Dispose();
                        break;
                    }

                    Volatile.Write(ref SampleIndex, sampleIndex);
                    PostBatchResult(result, generation, segmentIndex);
                    double sec = sampleIndex / (double)SamplingRate;
                    double absoluteSec = segmentIndex * SegmentDuration + sec;
                    if (Math.Abs(absoluteSec - lastVideoSync) >= 0.2)
                    {
                        lastVideoSync = absoluteSec;
                        SyncVideoToTime(absoluteSec, generation);
                    }

                    int sleepMs = (int)Math.Floor(batchDurationMs - cycle.Elapsed.TotalMilliseconds);
                    if (sleepMs > 0)
                    {
                        Thread.Sleep(sleepMs);
                    }
                }

                if (IsCurrent(generation) && sampleIndex >= data.Count)
                {
                    PostSegmentCompleted(generation, segmentIndex);
                }
            }
            catch (ThreadInterruptedException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                if (generation == Volatile.Read(ref ProcessGeneration))
                {
                    Run = false;
                    ReportError("An error occurred during signal processing.", ex);
                    TryBeginInvoke(() =>
                    {
                        SetBackground(BackColor);
                        btnStart.Text = "▶";
                        btnStart.FillColor = Color.FromArgb(11, 12, 25);
                    });
                }
            }
        }

        private static void PrimeContext(List<int> data, int startSampleIndex, bool unitConversion, ProcessingContext context)
        {
            if (data == null || context == null || startSampleIndex <= 0)
            {
                return;
            }

            int end = Math.Max(0, Math.Min(startSampleIndex, data.Count));
            int begin = Math.Max(0, end - WindowSize);
            for (int i = begin; i < end; i++)
            {
                AddSlidingSample(context, SignalMath.ToSelectedUnit(data[i], unitConversion));
            }
        }

        private BatchResult CalculateBatch(List<int> data, int startIndex, int count, bool unitConversion, bool powerMode, ProcessingContext context)
        {
            int rawCapacity = (count + Batch - 1) / Batch;
            BatchResult result = new BatchResult
            {
                RawTimes = new double[rawCapacity],
                RawValues = new double[rawCapacity]
            };
            for (int i = 0; i < count; i++)
            {
                int index = startIndex + i;
                double amplitude = SignalMath.ToSelectedUnit(data[index], unitConversion);
                AddSlidingSample(context, amplitude);
                if (index % Batch == 0)
                {
                    result.RawTimes[result.RawCount] = index / (double)SamplingRate;
                    result.RawValues[result.RawCount] = SignalMath.FeatureValue(amplitude, powerMode);
                    result.RawCount++;
                }
            }

            int endIndex = startIndex + count;
            result.EndIndex = endIndex;
            AdvanceSense(context, context.SegmentStart + endIndex, result);
            result.HasSense = true;
            result.Attention = context.Attention;
            result.Meditation = context.Meditation;
            result.Artifact = context.Artifact;
            if (context.SlidingWindowCount < WindowSize)
            {
                return result;
            }

            if (endIndex % SamplingRate == 0)
            {
                result.HasRms = true;
                result.RmsTime = endIndex / (double)SamplingRate;
                result.Rms = CalculateRms(context, powerMode);
            }

            for (int i = 0; i < WindowSize; i++)
            {
                int sourceIndex = (context.SlidingWindowHead + i) % WindowSize;
                context.FourierBuffer[i] = new Complex(context.SlidingWindow[sourceIndex] * HannWindow[i], 0);
            }

            Fourier.Forward(context.FourierBuffer, FourierOptions.Matlab);
            for (int i = 0; i < context.Magnitude.Length; i++)
            {
                double magnitude = context.FourierBuffer[i].Magnitude / WindowSize;
                if (i != 0)
                {
                    magnitude *= 2.0;
                }

                context.Magnitude[i] = magnitude / HannCoherentGain;
            }

            result.HasSpectrum = true;
            result.SpectrumTime = endIndex / (double)SamplingRate;
            result.Delta = Get(context.Magnitude, 1, 3, powerMode);
            result.Theta = Get(context.Magnitude, 4, 7, powerMode);
            result.AlphaLow = Get(context.Magnitude, 8, 9, powerMode);
            result.AlphaHigh = Get(context.Magnitude, 10, 12, powerMode);
            result.BetaLow = Get(context.Magnitude, 13, 17, powerMode);
            result.BetaHigh = Get(context.Magnitude, 18, 30, powerMode);
            result.GammaLow = Get(context.Magnitude, 31, 40, powerMode);
            result.GammaHigh = Get(context.Magnitude, 41, 50, powerMode);
            int minBin = MinFrequency;
            int maxBin = (int)(MaxFrequency * WindowSize / (double)SamplingRate);
            maxBin = Math.Min(maxBin, context.Magnitude.Length - 1);
            double[] slice = new double[maxBin - minBin + 1];
            double unitCorrection = HeatmapUnitCorrection(unitConversion);
            for (int i = minBin; i <= maxBin; i++)
            {
                double feature = SignalMath.FeatureValue(context.Magnitude[i], powerMode);
                double val = powerMode ? 10.0 * Math.Log10(feature + 1e-12) : 20.0 * Math.Log10(feature + 1e-12);
                val += unitCorrection;
                val -= 10.0 * Math.Log10(i + 1);
                slice[i - minBin] = val;
            }

            SmoothTime(slice, context);
            context.Spectrogram[context.SpectrogramHead] = slice;
            context.SpectrogramHead = (context.SpectrogramHead + 1) % context.Spectrogram.Length;
            if (context.SpectrogramCount < context.Spectrogram.Length)
            {
                context.SpectrogramCount++;
            }

            context.HeatmapCounter++;
            if (context.HeatmapCounter >= 2)
            {
                context.HeatmapCounter = 0;
                try
                {
                    result.Heatmap = CreateHeatmapBitmap(context.Spectrogram, context.SpectrogramCount, context.SpectrogramHead, Math.Max(10, HeatmapWidth), Math.Max(10, HeatmapHeight));
                }
                catch (Exception ex)
                {
                    ReportError("An error occurred while generating the heatmap.", ex);
                }
            }

            return result;
        }

        private void PostBatchResult(BatchResult result, int generation, int segmentIndex)
        {
            bool posted = TryBeginInvoke(() =>
            {
                if (generation != Volatile.Read(ref ProcessGeneration) || segmentIndex != SegmentIndex || IsDisposed || Disposing)
                {
                    result.Heatmap?.Dispose();
                    return;
                }

                ApplyBatchResult(result);
            });
            if (!posted)
            {
                result.Heatmap?.Dispose();
            }
        }

        private void ApplyBatchResult(BatchResult result)
        {
            Series rawSeries = chtRaw.Series[0];
            for (int i = 0; i < result.RawCount; i++)
            {
                rawSeries.Points.AddXY(result.RawTimes[i], result.RawValues[i]);
            }

            if (result.ArtifactMarkerTimes != null)
            {
                for (int i = 0; i < result.ArtifactMarkerTimes.Count; i++)
                {
                    ChartHelper.AddArtifactMarker(chtRaw, artifactMarkers, artifactMarkersEnabled, result.ArtifactMarkerTimes[i]);
                }
            }

            if (result.HasSense)
            {
                SetSenseBars(result.Attention, result.Meditation, result.Artifact);
            }

            if (result.HasRms)
            {
                StoreRawRms(result.RmsTime, result.Rms);
            }

            if (result.HasSpectrum)
            {
                Update(chtDelta, result.SpectrumTime, result.Delta);
                Update(chtTheta, result.SpectrumTime, result.Theta);
                UpdateMulti(chtAlpha, result.SpectrumTime, result.AlphaLow, 0);
                UpdateMulti(chtAlpha, result.SpectrumTime, result.AlphaHigh, 1);
                UpdateMulti(chtBeta, result.SpectrumTime, result.BetaLow, 0);
                UpdateMulti(chtBeta, result.SpectrumTime, result.BetaHigh, 1);
                UpdateMulti(chtGamma, result.SpectrumTime, result.GammaLow, 0);
                UpdateMulti(chtGamma, result.SpectrumTime, result.GammaHigh, 1);
            }

            double sec = result.EndIndex / (double)SamplingRate;
            SetElapsedTime(SegmentIndex, sec);
            if (result.EndIndex % SamplingRate == 0)
            {
                ChartHelper.UpdateRobustYAxis(chtRaw, FeatureMode == 1);
                RebuildRmsChart();
                if (!seeking)
                {
                    SetTrack(result.EndIndex);
                }
            }

            if (result.Heatmap != null)
            {
                Bitmap old = picHeatmap.Image as Bitmap;
                picHeatmap.Image = result.Heatmap;
                old?.Dispose();
            }
        }

        private void PostSegmentCompleted(int generation, int completedSegmentIndex)
        {
            TryBeginInvoke(() =>
            {
                if (generation != Volatile.Read(ref ProcessGeneration) || completedSegmentIndex != SegmentIndex)
                {
                    return;
                }

                if (stopAtEnd)
                {
                    Run = false;
                    thProcess = null;
                    Pause.Set();
                    SetBackground(BackColor);
                    btnStart.Text = "▶";
                    btnStart.FillColor = Color.FromArgb(11, 12, 25);
                    return;
                }

                if (SegmentIndex < Sample.Count - 1)
                {
                    Run = false;
                    SegmentIndex++;
                    SampleIndex = 0;
                    cmbSegment.SelectedIndexChanged -= cmbSegment_SelectedIndexChanged;
                    cmbSegment.SelectedIndex = SegmentIndex;
                    cmbSegment.SelectedIndexChanged += cmbSegment_SelectedIndexChanged;
                    ClearGraph();
                    foreach (var chart in new[]
                    {
                        chtRaw,
                        chtDelta,
                        chtTheta,
                        chtAlpha,
                        chtBeta,
                        chtGamma
                    })
                    {
                        FixGraph(chart);
                    }

                    UpdateAxisTitles();
                    SetBackground(Color.White);
                    SetElapsedTime(SegmentIndex, 0.0);
                    trkSignal.Value = 0;
                    StartProcessing(false);
                    SyncVideoToTime(SegmentIndex * SegmentDuration, ProcessGeneration);
                    btnStart.Text = "❚❚";
                    btnStart.FillColor = Color.FromArgb(81, 88, 164);
                }
                else
                {
                    Run = false;
                    thProcess = null;
                    SetBackground(BackColor);
                    btnStart.Text = "▶";
                    btnStart.FillColor = Color.FromArgb(11, 12, 25);
                }
            });
        }

        private int FindSenseCursor(int globalSampleIndex)
        {
            int low = 0;
            int high = SenseSnapshots.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (SenseSnapshots[middle].SampleIndex < globalSampleIndex)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            return low;
        }

        private void InitSense(ProcessingContext context, int startIndex)
        {
            int start = Math.Max(0, startIndex);
            int cursor = FindSenseCursor(start);
            context.SenseCursor = cursor;
            context.Attention = cursor > 0 ? SenseSnapshots[cursor - 1].Attention : 0;
            context.Meditation = cursor > 0 ? SenseSnapshots[cursor - 1].Meditation : 0;
            context.Artifact = 0;
            context.Events = selectedEvents;
            int low = 0;
            int high = context.Events.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (context.Events[middle].Index < start)
                    low = middle + 1;
                else
                    high = middle;
            }

            context.EventCursor = low;
            if (low > 0 && start - context.Events[low - 1].Index < SamplingRate)
            {
                context.LastEvent = context.Events[low - 1].Index;
                context.Artifact = context.Events[low - 1].Strength;
            }
        }

        private void AdvanceSense(ProcessingContext context, int end, BatchResult result)
        {
            while (context.SenseCursor < SenseSnapshots.Count && SenseSnapshots[context.SenseCursor].SampleIndex < end)
            {
                SenseSnapshot sense = SenseSnapshots[context.SenseCursor++];
                context.Attention = sense.Attention;
                context.Meditation = sense.Meditation;
            }

            if (end - context.LastEvent > SamplingRate)
                context.Artifact = 0;
            while (context.EventCursor < context.Events.Count && context.Events[context.EventCursor].Index < end)
            {
                ArtifactEvent item = context.Events[context.EventCursor++];
                context.LastEvent = item.Index;
                context.Artifact = item.Strength;
                int local = item.Index - context.SegmentStart;
                if (result != null && local >= 0 && local < SamplesPerSegment)
                {
                    if (result.ArtifactMarkerTimes == null)
                        result.ArtifactMarkerTimes = new List<double>();
                    double time = item.Source == EventSource.Legacy ? Math.Floor(local / (double)SamplingRate) + 1.0 : local / (double)SamplingRate;
                    result.ArtifactMarkerTimes.Add(time);
                }
            }
        }

        private void ShowSense(int segmentIndex, int sampleIndex)
        {
            ProcessingContext context = new ProcessingContext();
            int globalSampleIndex = Math.Max(0, segmentIndex) * SamplesPerSegment + Math.Max(0, sampleIndex);
            InitSense(context, globalSampleIndex);
            SetSenseBars(context.Attention, context.Meditation, context.Artifact);
        }

        private void SetSenseBars(int attention, int meditation, int artifact)
        {
            int attentionValue = Math.Max(0, Math.Min(ESenseMaximum, attention));
            int meditationValue = Math.Max(0, Math.Min(ESenseMaximum, meditation));
            int artifactValue = Math.Max(0, Math.Min(MaxArtifactStrength, artifact));
            if (prgAttention != null && !prgAttention.IsDisposed && prgAttention.Value != attentionValue)
            {
                prgAttention.Value = attentionValue;
            }

            if (prgMeditation != null && !prgMeditation.IsDisposed && prgMeditation.Value != meditationValue)
            {
                prgMeditation.Value = meditationValue;
            }

            if (prgArtifact != null && !prgArtifact.IsDisposed && prgArtifact.Value != artifactValue)
            {
                prgArtifact.Value = artifactValue;
            }
        }

        private void SetElapsedTime(int segmentIndex, double segmentSeconds)
        {
            if (txtElapsedTime == null || txtElapsedTime.IsDisposed)
            {
                return;
            }

            double totalSeconds = Math.Max(0, segmentIndex) * (double)SegmentDuration + Math.Max(0.0, segmentSeconds);
            string formatted = FormatElapsedTime(totalSeconds);
            if (!string.Equals(txtElapsedTime.Text, formatted, StringComparison.Ordinal))
            {
                txtElapsedTime.Text = formatted;
            }
        }

        private static string FormatElapsedTime(double totalSeconds)
        {
            if (double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds) || totalSeconds < 0.0)
            {
                totalSeconds = 0.0;
            }

            long wholeSeconds = (long)Math.Floor(totalSeconds);
            long hours = wholeSeconds / 3600;
            long minutes = (wholeSeconds % 3600) / 60;
            long seconds = wholeSeconds % 60;
            return $"{hours:00}:{minutes:00}:{seconds:00}";
        }

        private static void AddSlidingSample(ProcessingContext context, double value)
        {
            if (context.SlidingWindowCount < WindowSize)
            {
                int targetIndex = (context.SlidingWindowHead + context.SlidingWindowCount) % WindowSize;
                context.SlidingWindow[targetIndex] = value;
                context.SlidingWindowCount++;
                return;
            }

            context.SlidingWindow[context.SlidingWindowHead] = value;
            context.SlidingWindowHead = (context.SlidingWindowHead + 1) % WindowSize;
        }

        private static double CalculateRms(ProcessingContext context, bool powerMode)
        {
            double sumSquares = 0.0;
            for (int i = 0; i < WindowSize; i++)
            {
                double value = SignalMath.FeatureValue(context.SlidingWindow[i], powerMode);
                sumSquares += value * value;
            }

            return Math.Sqrt(sumSquares / WindowSize);
        }

        private static double[] CreateHann(int n)
        {
            double[] w = new double[n];
            for (int i = 0; i < n; i++)
            {
                w[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (n - 1)));
            }

            return w;
        }

        private static double Get(double[] mag, double f1, double f2, bool powerMode)
        {
            int b1 = (int)Math.Floor(f1 * WindowSize / (double)SamplingRate);
            int b2 = (int)Math.Ceiling(f2 * WindowSize / (double)SamplingRate);
            b1 = Math.Max(0, b1);
            b2 = Math.Min(mag.Length - 1, b2);
            double sum = 0;
            for (int i = b1; i <= b2; i++)
            {
                sum += SignalMath.FeatureValue(mag[i], powerMode);
            }

            return sum / (b2 - b1 + 1);
        }

        private static void SmoothTime(double[] slice, ProcessingContext context)
        {
            if (context.SpectrogramCount <= 0)
            {
                return;
            }

            int prev = (context.SpectrogramHead - 1 + context.Spectrogram.Length) % context.Spectrogram.Length;
            double[] prevCol = context.Spectrogram[prev];
            if (prevCol == null)
            {
                return;
            }

            int length = Math.Min(slice.Length, prevCol.Length);
            for (int i = 0; i < length; i++)
            {
                slice[i] = 0.75 * prevCol[i] + 0.25 * slice[i];
            }
        }

        private static double HeatmapUnitCorrection(bool unitConversion)
        {
            return unitConversion ? 0.0 : 20.0 * Math.Log10(SignalMath.UnitConversionFactor);
        }

        private void cmbUnit_SelectedIndexChanged(object sender, EventArgs e)
        {
            bool wasActive = HasActiveWorker();
            bool wasPaused = wasActive && !Pause.IsSet;
            StopProcessing();
            switch (cmbUnit.SelectedIndex)
            {
                case 0:
                    UnitConversion = false;
                    break;
                case 1:
                    UnitConversion = true;
                    break;
                default:
                    UnitConversion = false;
                    break;
            }

            UpdateAxisTitles();
            SampleIndex = ClampIndex(Volatile.Read(ref SampleIndex));
            ClearGraph();
            ShowSense(SegmentIndex, SampleIndex);
            double sec = SampleIndex / (double)SamplingRate;
            if (wasActive)
            {
                StartProcessing(wasPaused);
                SyncVideoToTime(SegmentIndex * SegmentDuration + sec, ProcessGeneration);
            }
            else
            {
                SyncVideoToTime(SegmentIndex * SegmentDuration + sec, -1);
            }

            SetElapsedTime(SegmentIndex, sec);
            SetBackground(wasActive && !wasPaused ? Color.White : BackColor);
            btnStart.Text = wasActive && !wasPaused ? "❚❚" : "▶";
            btnStart.FillColor = wasActive && !wasPaused ? Color.FromArgb(81, 88, 164) : Color.FromArgb(11, 12, 25);
            chtRaw.Invalidate();
            btnStart.Focus();
        }

        private void cmbFeature_SelectedIndexChanged(object sender, EventArgs e)
        {
            bool wasActive = HasActiveWorker();
            bool wasPaused = wasActive && !Pause.IsSet;
            StopProcessing();
            FeatureMode = cmbFeature.SelectedIndex;
            UpdateAxisTitles();
            SampleIndex = ClampIndex(Volatile.Read(ref SampleIndex));
            ClearGraph();
            ShowSense(SegmentIndex, SampleIndex);
            double sec = SampleIndex / (double)SamplingRate;
            if (wasActive)
            {
                StartProcessing(wasPaused);
                SyncVideoToTime(SegmentIndex * SegmentDuration + sec, ProcessGeneration);
            }
            else
            {
                SyncVideoToTime(SegmentIndex * SegmentDuration + sec, -1);
            }

            SetElapsedTime(SegmentIndex, sec);
            SetBackground(wasActive && !wasPaused ? Color.White : BackColor);
            btnStart.Text = wasActive && !wasPaused ? "❚❚" : "▶";
            btnStart.FillColor = wasActive && !wasPaused ? Color.FromArgb(81, 88, 164) : Color.FromArgb(11, 12, 25);
            chtRaw.Invalidate();
            btnStart.Focus();
        }

        private void UpdateAxisTitles()
        {
            string unit = cmbUnit.SelectedIndex == 0 ? "ADC" : "µV";
            string feature = cmbFeature.SelectedIndex == 1 ? "Pow" : "Amp";
            string title = $"{feature} [{unit}]";
            foreach (var chart in new[]
            {
                chtRaw,
                chtDelta,
                chtTheta,
                chtAlpha,
                chtBeta,
                chtGamma
            })
            {
                if (chart.ChartAreas.Count > 0)
                {
                    chart.ChartAreas[0].AxisY.Title = title;
                }
            }

            UpdateRmsPresentation();
        }

        private void ResetRawAxis()
        {
            ChartHelper.ResetYAxis(chtRaw);
        }

        private void SetBackground(Color bg)
        {
            ChartHelper.SetBackground(bg, chtRMS, chtRaw, chtDelta, chtTheta, chtAlpha, chtBeta, chtGamma, chtRMS);
        }

        private void FixGraph(Chart chart)
        {
            if (chart.ChartAreas.Count == 0)
            {
                chart.ChartAreas.Add(new ChartArea());
            }

            ChartArea area = chart.ChartAreas[0];
            area.Position.Auto = false;
            area.Position.X = 0;
            area.Position.Y = 5;
            area.Position.Width = 100;
            area.Position.Height = 95;
            area.AxisX.Minimum = 0;
            area.AxisX.Maximum = SegmentDuration;
            area.AxisX.Interval = 5;
            area.AxisX.Title = "Time [s]";
            area.AxisX.TitleAlignment = StringAlignment.Center;
            area.AxisX.TitleFont = new Font("Calibri", 8.0f, FontStyle.Regular);
            area.AxisX.TitleForeColor = Color.Black;
            area.AxisX.LabelStyle.Format = "0";
            area.AxisX.CustomLabels.Clear();
            for (int second = 5; second <= 60; second += 5)
            {
                double from = second == 60 ? 59.0 : second - 2.5;
                double to = second == 60 ? 61.0 : second + 2.5;
                ChartHelper.AddSecondAxisLabel(area.AxisX, second, from, to);
            }

            area.AxisY.LabelStyle.Font = new Font("Calibri", 8f);
            area.AxisY.TitleFont = new Font("Calibri", 8.0f, FontStyle.Regular);
            area.AxisY.TitleAlignment = StringAlignment.Center;
            area.AxisY.IsStartedFromZero = false;
            area.AxisX.MajorGrid.LineColor = Color.LightGray;
            area.AxisY.MajorGrid.LineColor = Color.LightGray;
            area.ShadowColor = Color.Transparent;
            SetPlotBounds(chart);
            foreach (Legend legend in chart.Legends)
            {
                legend.Position.Auto = false;
                legend.Position.Y = 87f;
                legend.Position.Height = 12f;
                legend.LegendStyle = LegendStyle.Row;
                legend.Alignment = StringAlignment.Far;
                legend.IsEquallySpacedItems = false;
                legend.ItemColumnSpacing = 18;
                legend.TextWrapThreshold = 0;
                legend.Font = new Font("Calibri", 8.25f, FontStyle.Regular);
                AlignLegend(chart, legend);
            }
        }

        private static void AlignLegend(Chart chart, Legend legend)
        {
            if (chart == null || legend == null || chart.IsDisposed)
            {
                return;
            }

            const float commonRightEdgePercent = 98.0f;
            const float commonLegendWidthPercent = 36.0f;
            legend.Position.X = commonRightEdgePercent - commonLegendWidthPercent;
            legend.Position.Width = commonLegendWidthPercent;
        }

        private void ClearGraph()
        {
            artifactMarkers.Clear();
            RawRmsPoints.Clear();
            foreach (var chart in new[]
            {
                chtRaw,
                chtDelta,
                chtTheta,
                chtAlpha,
                chtBeta,
                chtGamma,
                chtRMS
            })
            {
                foreach (var s in chart.Series)
                {
                    s.Points.Clear();
                }
            }

            UpdateRmsUiVisibility();
            if (chtRaw != null && !chtRaw.IsDisposed && chtRaw.ChartAreas.Count > 0)
            {
                chtRaw.ChartAreas[0].AxisX.StripLines.Clear();
            }

            ResetRawAxis();
            if (chtRMS != null && !chtRMS.IsDisposed && chtRMS.ChartAreas.Count > 0)
            {
                chtRMS.ChartAreas[0].AxisX.ScaleView.Position = 0.5;
            }

            ClearHeatmap();
        }

        private static void Update(Chart chart, double x, double val)
        {
            chart.Series[0].Points.AddXY(x, val);
        }

        private static void UpdateMulti(Chart chart, double x, double val, int idx)
        {
            chart.Series[idx].Points.AddXY(x, val);
        }

        private void SetupRmsSelector()
        {
            if (cmbRMS == null || cmbRMS.IsDisposed)
            {
                return;
            }

            cmbRMS.SelectedIndexChanged -= cmbRMS_SelectedIndexChanged;
            cmbRMS.Items.Clear();
            cmbRMS.Items.AddRange(new object[] { "Raw", "Delta", "Theta", "Alpha", "Beta", "Gamma" });
            cmbRMS.SelectedIndex = 0;
            cmbRMS.SelectedIndexChanged += cmbRMS_SelectedIndexChanged;
            cmbRMS.Visible = false;
        }

        private void SetupRmsChart()
        {
            if (chtRMS == null || chtRMS.IsDisposed)
            {
                return;
            }

            if (chtRMS.ChartAreas.Count == 0)
            {
                chtRMS.ChartAreas.Add(new ChartArea("RmsArea"));
            }

            Color statisticsBackColor = chtRMS.Parent != null ? chtRMS.Parent.BackColor : BackColor;
            ChartArea area = chtRMS.ChartAreas[0];
            area.Name = "RmsArea";
            area.BackColor = statisticsBackColor;
            area.BackSecondaryColor = statisticsBackColor;
            area.BorderColor = statisticsBackColor;
            area.BorderDashStyle = ChartDashStyle.NotSet;
            area.BorderWidth = 0;
            area.AxisX.Minimum = 0.5;
            area.AxisX.Maximum = SegmentDuration + 0.5;
            area.AxisX.Interval = 1;
            area.AxisX.IntervalOffset = 0.0;
            area.AxisX.LabelStyle.Interval = 1;
            area.AxisX.LabelStyle.IntervalOffset = 0.0;
            area.AxisX.LabelStyle.Format = "0";
            area.AxisX.CustomLabels.Clear();
            for (int second = 1; second <= SegmentDuration; second++)
            {
                ChartHelper.AddSecondAxisLabel(area.AxisX, second, second - 0.5, second + 0.5);
            }

            area.AxisX.MajorGrid.Interval = 1;
            area.AxisX.MajorGrid.IntervalOffset = 0.0;
            area.AxisX.MajorTickMark.Interval = 1;
            area.AxisX.MajorTickMark.IntervalOffset = 0.0;
            area.AxisX.Title = "Time [s]";
            area.AxisX.TitleAlignment = StringAlignment.Center;
            area.AxisX.TitleFont = new Font("Tahoma", 8.25f, FontStyle.Bold);
            area.AxisX.TitleForeColor = StatisticsDarkColor;
            area.AxisX.LabelStyle.Font = new Font("Tahoma", 8.0f, FontStyle.Regular);
            area.AxisX.LabelStyle.ForeColor = StatisticsDarkColor;
            area.AxisX.LineColor = StatisticsDarkColor;
            area.AxisX.MajorGrid.LineColor = StatisticsGridColor;
            area.AxisX.MajorGrid.LineDashStyle = ChartDashStyle.Dot;
            area.AxisX.ScaleView.Size = StatisticsVisibleSeconds;
            area.AxisX.ScaleView.Position = 0.5;
            area.AxisX.ScaleView.Zoomable = false;
            area.AxisX.ScrollBar.Enabled = true;
            area.AxisX.ScrollBar.IsPositionedInside = false;
            area.AxisX.ScrollBar.ButtonStyle = ScrollBarButtonStyles.SmallScroll;
            area.AxisX.ScrollBar.Size = 12;
            area.AxisX.ScrollBar.BackColor = statisticsBackColor;
            area.AxisX.ScrollBar.ButtonColor = StatisticsDarkColor;
            area.AxisX.ScrollBar.LineColor = statisticsBackColor;
            area.AxisY.TitleFont = new Font("Tahoma", 8.25f, FontStyle.Bold);
            area.AxisY.TitleForeColor = StatisticsDarkColor;
            area.AxisY.LabelStyle.Font = new Font("Tahoma", 8.0f, FontStyle.Regular);
            area.AxisY.LabelStyle.ForeColor = StatisticsDarkColor;
            area.AxisY.LabelStyle.Format = "0";
            area.AxisY.LineColor = StatisticsDarkColor;
            area.AxisY.IsStartedFromZero = true;
            area.AxisY.Minimum = 0.0;
            area.AxisY.MajorGrid.LineColor = StatisticsGridColor;
            area.AxisY.MajorGrid.LineDashStyle = ChartDashStyle.Dot;
            area.ShadowColor = Color.Transparent;
            area.Position.Auto = true;
            area.InnerPlotPosition.Auto = false;
            area.InnerPlotPosition.X = 9.0f;
            area.InnerPlotPosition.Y = 12.0f;
            area.InnerPlotPosition.Width = 88.0f;
            area.InnerPlotPosition.Height = 64.0f;
            chtRMS.BackColor = statisticsBackColor;
            chtRMS.BackSecondaryColor = statisticsBackColor;
            chtRMS.BorderlineColor = statisticsBackColor;
            chtRMS.BorderlineDashStyle = ChartDashStyle.NotSet;
            chtRMS.BorderlineWidth = 0;
            chtRMS.BorderSkin.BackColor = statisticsBackColor;
            chtRMS.BorderSkin.PageColor = statisticsBackColor;
            chtRMS.BorderSkin.SkinStyle = BorderSkinStyle.None;
            chtRMS.Palette = ChartColorPalette.None;
            chtRMS.AntiAliasing = AntiAliasingStyles.All;
            chtRMS.TextAntiAliasingQuality = TextAntiAliasingQuality.High;
            chtRMS.Series.Clear();
            Series rmsSeries = new Series("RMS")
            {
                ChartArea = area.Name,
                ChartType = SeriesChartType.Column,
                XValueType = ChartValueType.Int32,
                YValueType = ChartValueType.Int32,
                IsXValueIndexed = false,
                Color = StatisticsDarkColor,
                BorderColor = StatisticsDarkColor,
                BorderWidth = 0,
                IsValueShownAsLabel = true,
                Font = new Font("Tahoma", 8.0f, FontStyle.Bold),
                LabelForeColor = StatisticsDarkColor
            };
            rmsSeries["PointWidth"] = "0.62";
            rmsSeries["LabelStyle"] = "Top";
            rmsSeries.SmartLabelStyle.Enabled = true;
            rmsSeries.SmartLabelStyle.AllowOutsidePlotArea = LabelOutsidePlotAreaStyle.Yes;
            rmsSeries.SmartLabelStyle.MovingDirection = LabelAlignmentStyles.Top | LabelAlignmentStyles.Left | LabelAlignmentStyles.Right;
            chtRMS.Series.Add(rmsSeries);
            chtRMS.Legends.Clear();
            chtRMS.Titles.Clear();
            Title title = new Title("Raw RMS", Docking.Top, new Font("Tahoma", 10.5f, FontStyle.Bold), StatisticsDarkColor);
            title.BackColor = Color.Transparent;
            title.Visible = false;
            title.DockedToChartArea = area.Name;
            title.IsDockedInsideChartArea = false;
            title.Alignment = ContentAlignment.MiddleCenter;
            chtRMS.Titles.Add(title);
            UpdateRmsPresentation();
        }

        private void cmbRMS_SelectedIndexChanged(object sender, EventArgs e)
        {
            UpdateRmsPresentation();
            RebuildRmsChart();
            if (chtRMS != null && !chtRMS.IsDisposed)
            {
                chtRMS.Invalidate();
            }
        }

        private Chart GetRmsSourceChart()
        {
            switch (cmbRMS == null ? 0 : cmbRMS.SelectedIndex)
            {
                case 1:
                    return chtDelta;
                case 2:
                    return chtTheta;
                case 3:
                    return chtAlpha;
                case 4:
                    return chtBeta;
                case 5:
                    return chtGamma;
                default:
                    return chtRaw;
            }
        }

        private string GetRmsSourceName()
        {
            switch (cmbRMS == null ? 0 : cmbRMS.SelectedIndex)
            {
                case 1:
                    return "Delta";
                case 2:
                    return "Theta";
                case 3:
                    return "Alpha";
                case 4:
                    return "Beta";
                case 5:
                    return "Gamma";
                default:
                    return "Raw";
            }
        }

        private void UpdateRmsPresentation()
        {
            if (chtRMS == null || chtRMS.IsDisposed || chtRMS.ChartAreas.Count == 0)
            {
                return;
            }

            Chart source = GetRmsSourceChart();
            string yTitle = cmbFeature != null && cmbFeature.SelectedIndex == 1 ? "Pow [" + (cmbUnit != null && cmbUnit.SelectedIndex == 0 ? "ADC" : "µV") + "]" : "Amp [" + (cmbUnit != null && cmbUnit.SelectedIndex == 0 ? "ADC" : "µV") + "]";
            if (source != null && !source.IsDisposed && source.ChartAreas.Count > 0 && !string.IsNullOrWhiteSpace(source.ChartAreas[0].AxisY.Title))
            {
                yTitle = source.ChartAreas[0].AxisY.Title;
            }

            chtRMS.ChartAreas[0].AxisY.Title = yTitle;
            if (chtRMS.Titles.Count > 0)
            {
                chtRMS.Titles[0].Text = GetRmsSourceName() + " RMS";
            }
        }

        private void StoreRawRms(double timeSeconds, double rms)
        {
            int second = Math.Max(1, Math.Min(SegmentDuration, (int)Math.Round(timeSeconds)));
            RmsPoint point = new RmsPoint
            {
                Second = second,
                Rms = rms
            };
            if (RawRmsPoints.Count > 0 && RawRmsPoints[RawRmsPoints.Count - 1].Second == second)
            {
                RawRmsPoints[RawRmsPoints.Count - 1] = point;
            }
            else
            {
                RawRmsPoints.Add(point);
            }
        }

        private void RebuildRmsChart()
        {
            if (chtRMS == null || chtRMS.IsDisposed || chtRMS.Series.Count < 1)
            {
                return;
            }

            DataPointCollection rmsPoints = chtRMS.Series[0].Points;
            rmsPoints.Clear();
            int latestSecond = 0;
            if (cmbRMS == null || cmbRMS.SelectedIndex <= 0)
            {
                for (int i = 0; i < RawRmsPoints.Count; i++)
                {
                    RmsPoint point = RawRmsPoints[i];
                    AddRmsChartPoint(point.Second, point.Rms);
                    latestSecond = Math.Max(latestSecond, point.Second);
                }
            }
            else
            {
                Chart source = GetRmsSourceChart();
                int completedSecond = Math.Max(0, Math.Min(SegmentDuration, (int)Math.Floor(Volatile.Read(ref SampleIndex) / (double)SamplingRate + 1e-9)));
                if (source != null && !source.IsDisposed)
                {
                    double[] sumSquares = new double[SegmentDuration + 1];
                    int[] counts = new int[SegmentDuration + 1];
                    foreach (Series series in source.Series)
                    {
                        foreach (DataPoint point in series.Points)
                        {
                            if (point == null || point.YValues == null || point.YValues.Length == 0)
                            {
                                continue;
                            }

                            double time = point.XValue;
                            double value = point.YValues[0];
                            if (double.IsNaN(time) || double.IsInfinity(time) || double.IsNaN(value) || double.IsInfinity(value))
                            {
                                continue;
                            }

                            int second = (int)Math.Floor(time) + 1;
                            if (second < 1 || second > completedSecond || second > SegmentDuration)
                            {
                                continue;
                            }

                            sumSquares[second] += value * value;
                            counts[second]++;
                        }
                    }

                    for (int second = 1; second <= completedSecond; second++)
                    {
                        if (counts[second] <= 0)
                        {
                            continue;
                        }

                        double rms = Math.Sqrt(sumSquares[second] / counts[second]);
                        AddRmsChartPoint(second, rms);
                        latestSecond = second;
                    }
                }
            }

            UpdateRmsPresentation();
            ChartHelper.UpdateRmsYAxis(chtRMS);
            ChartHelper.ScrollRmsToLatest(chtRMS, latestSecond, SegmentDuration, StatisticsVisibleSeconds);
            UpdateRmsUiVisibility();
            chtRMS.Invalidate();
        }

        private void UpdateRmsUiVisibility()
        {
            if (chtRMS == null || chtRMS.IsDisposed)
            {
                return;
            }

            bool visible = chtRMS.Series.Count > 0 && chtRMS.Series[0].Points.Count > 0;
            if (chtRMS.Titles.Count > 0)
            {
                chtRMS.Titles[0].Visible = visible;
            }

            if (cmbRMS != null && !cmbRMS.IsDisposed)
            {
                cmbRMS.Visible = visible;
            }
        }

        private void AddRmsChartPoint(int second, double rms)
        {
            if (chtRMS == null || chtRMS.IsDisposed || chtRMS.Series.Count < 1)
            {
                return;
            }

            int rmsInteger = Math.Max(0, (int)Math.Round(rms, MidpointRounding.AwayFromZero));
            DataPoint rmsPoint = new DataPoint(second, rmsInteger)
            {
                Label = ChartHelper.FormatStatisticValue(rmsInteger)
            };
            chtRMS.Series[0].Points.Add(rmsPoint);
        }

        private void Chart_MouseClick(object sender, MouseEventArgs e)
        {
            ChartHelper.OpenEnlargedChart(this, sender, e, ChartTitle, 50);
        }

        private void BindZoom()
        {
            ChartHelper.RegisterZoomHandlers(Chart_MouseClick, false, chtRaw, chtDelta, chtTheta, chtAlpha, chtBeta, chtGamma);
        }

        private void UnbindZoom()
        {
            ChartHelper.UnregisterZoomHandlers(Chart_MouseClick, chtRaw, chtDelta, chtTheta, chtAlpha, chtBeta, chtGamma);
        }

        private string ChartTitle(Chart chart)
        {
            if (ReferenceEquals(chart, chtRaw))
            {
                return "Raw Window";
            }

            if (ReferenceEquals(chart, chtDelta))
            {
                return "Delta Window";
            }

            if (ReferenceEquals(chart, chtTheta))
            {
                return "Theta Window";
            }

            if (ReferenceEquals(chart, chtAlpha))
            {
                return "Alpha Window";
            }

            if (ReferenceEquals(chart, chtBeta))
            {
                return "Beta Window";
            }

            if (ReferenceEquals(chart, chtGamma))
            {
                return "Gamma Window";
            }

            if (ReferenceEquals(chart, chtRMS))
            {
                return GetRmsSourceName() + " RMS Window";
            }

            return "Chart Window";
        }

        private void LayoutView()
        {
            if (chtRaw == null || chtDelta == null || chtTheta == null || chtAlpha == null || chtBeta == null || chtGamma == null || chtRMS == null || cmbRMS == null || pnlMultimodal == null || pnlControl == null)
            {
                return;
            }

            int clientWidth = Math.Max(1, ClientSize.Width);
            int clientHeight = Math.Max(1, ClientSize.Height);
            int scaledRightWidth = (int)Math.Round(clientWidth * (PreferredMultimodalWidth / (double)ReferenceClientWidth));
            int multimodalWidth = Math.Max(MinimumMultimodalWidth, Math.Min(PreferredMultimodalWidth, scaledRightWidth));
            int minimumChartWidth = Math.Min(560, Math.Max(320, clientWidth - MinimumMultimodalWidth - LayoutColumnGap - LayoutRightMargin));
            if (clientWidth - multimodalWidth - LayoutColumnGap - LayoutRightMargin < minimumChartWidth)
            {
                multimodalWidth = Math.Max(180, clientWidth - minimumChartWidth - LayoutColumnGap - LayoutRightMargin);
            }

            int chartWidth = Math.Max(1, clientWidth - multimodalWidth - LayoutColumnGap - LayoutRightMargin);
            Chart[] charts =
            {
                chtRaw,
                chtDelta,
                chtTheta,
                chtAlpha,
                chtBeta,
                chtGamma
            };
            int controlTop = Math.Max(LayoutTrackHeight + 6, clientHeight - pnlControl.Height - LayoutControlBottomMargin);
            pnlControl.Left = Math.Min(12, Math.Max(0, chartWidth - pnlControl.Width));
            pnlControl.Top = controlTop;
            int rmsLeft = Math.Min(Math.Max(0, chartWidth - 1), pnlControl.Right + StatisticsGap);
            int rmsWidth = Math.Max(1, chartWidth - rmsLeft);
            int rmsBottom = Math.Max(LayoutTrackHeight + 1, clientHeight - LayoutControlBottomMargin);
            int rmsHeight = Math.Max(120, Math.Min(StatisticsChartPreferredHeight, clientHeight / 3));
            int rmsTop = Math.Max(LayoutTrackHeight + 1, rmsBottom - rmsHeight);
            int selectorTop = Math.Max(LayoutTrackHeight + 1, rmsTop - StatisticsSelectorHeight - StatisticsGap);
            int chartBottom = Math.Max(LayoutTrackHeight + charts.Length, Math.Min(selectorTop, controlTop) - StatisticsGap);
            int availableChartHeight = Math.Max(charts.Length, chartBottom - LayoutTrackHeight);
            int baseChartHeight = availableChartHeight / charts.Length;
            int remainder = availableChartHeight % charts.Length;
            int y = LayoutTrackHeight;
            for (int i = 0; i < charts.Length; i++)
            {
                int height = baseChartHeight + (i < remainder ? 1 : 0);
                charts[i].SetBounds(0, y, chartWidth, Math.Max(1, height));
                y += height;
            }

            int selectorWidth = Math.Min(110, rmsWidth);
            cmbRMS.SetBounds(rmsLeft + Math.Max(0, rmsWidth - selectorWidth), selectorTop, selectorWidth, StatisticsSelectorHeight);
            chtRMS.SetBounds(rmsLeft, rmsTop, rmsWidth, Math.Max(1, rmsBottom - rmsTop));
            int multimodalLeft = chartWidth + LayoutColumnGap;
            int multimodalHeight = Math.Max(1, clientHeight - 24);
            pnlMultimodal.SetBounds(multimodalLeft, 12, Math.Max(1, clientWidth - multimodalLeft - LayoutRightMargin), multimodalHeight);
            if (picHeatmap != null && picVideo != null)
            {
                int insideWidth = Math.Max(1, pnlMultimodal.ClientSize.Width);
                int insideHeight = Math.Max(1, pnlMultimodal.ClientSize.Height);
                int videoHeight = Math.Max(1, (int)Math.Round(insideHeight * VideoHeightRatio));
                videoHeight = Math.Min(insideHeight, videoHeight);
                int heatmapHeight = Math.Max(0, insideHeight - videoHeight);
                picHeatmap.SetBounds(0, 0, insideWidth, heatmapHeight);
                picVideo.SetBounds(0, heatmapHeight, insideWidth, videoHeight);
            }

            UpdateHeatmapSize();
            AlignTrack();
        }

        private void SetPlotBounds(Chart chart)
        {
            if (chart == null || chart.IsDisposed || chart.ChartAreas.Count == 0)
            {
                return;
            }

            ChartArea area = chart.ChartAreas[0];
            area.InnerPlotPosition.Auto = false;
            area.InnerPlotPosition.X = ChartPlotLeftPercent;
            area.InnerPlotPosition.Y = ChartPlotTopPercent;
            area.InnerPlotPosition.Width = ChartPlotWidthPercent;
            area.InnerPlotPosition.Height = ChartPlotHeightPercent;
        }

        private void AlignTrack()
        {
            if (trkSignal == null || trkSignal.IsDisposed || chtRaw == null || chtRaw.IsDisposed || chtRaw.Width <= 0 || trkSignal.Parent == null)
            {
                return;
            }

            double plotLeftInChart = chtRaw.ClientSize.Width * (ChartPlotLeftPercent / 100.0);
            double plotWidthInChart = chtRaw.ClientSize.Width * (ChartPlotWidthPercent / 100.0);
            int plotLeft = chtRaw.Left + (int)Math.Round(plotLeftInChart);
            int plotRight = plotLeft + (int)Math.Round(plotWidthInChart);
            if (plotRight <= plotLeft)
            {
                return;
            }

            int trackerHalfWidth = Math.Max(0, trkSignal.TrackerSize.Width / 2);
            int desiredLeft = plotLeft - trackerHalfWidth;
            int desiredWidth = (plotRight - plotLeft) + (trackerHalfWidth * 2);
            int maximumRight = Math.Max(1, ClientSize.Width);
            desiredLeft = Math.Max(0, Math.Min(desiredLeft, maximumRight - 1));
            desiredWidth = Math.Max(1, Math.Min(desiredWidth, maximumRight - desiredLeft));
            if (trkSignal.Left != desiredLeft || trkSignal.Width != desiredWidth || trkSignal.Top != 0 || trkSignal.Height != LayoutTrackHeight)
            {
                trkSignal.SetBounds(desiredLeft, 0, desiredWidth, LayoutTrackHeight);
            }
        }

        private void picHeatmap_SizeChanged(object sender, EventArgs e)
        {
            UpdateHeatmapSize();
        }

        private void UpdateHeatmapSize()
        {
            if (picHeatmap == null)
            {
                return;
            }

            HeatmapWidth = Math.Max(10, picHeatmap.Width);
            HeatmapHeight = Math.Max(10, picHeatmap.Height);
        }

        private static void ReadVideo(Input data, string path, CancellationToken token)
        {
            VideoCapture capture = null;
            Bitmap image = null;
            try
            {
                token.ThrowIfCancellationRequested();
                capture = new VideoCapture(path);
                if (!capture.IsOpened())
                    throw new InvalidOperationException("The video file could not be opened.");
                using (Mat frame = new Mat())
                {
                    if (capture.Read(frame) && !frame.Empty())
                        image = BitmapConverter.ToBitmap(frame);
                }

                token.ThrowIfCancellationRequested();
                data.Capture = capture;
                data.Frame = image;
                capture = null;
                image = null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                data.VideoError = ex;
            }
            finally
            {
                capture?.Dispose();
                image?.Dispose();
            }
        }

        private void SyncVideoToTime(double sec, int generation)
        {
            if (!IsHandleCreated || IsDisposed || Disposing)
            {
                return;
            }

            Bitmap bmp = null;
            try
            {
                lock (VideoLock)
                {
                    if (Cap == null || !Cap.IsOpened())
                    {
                        return;
                    }

                    Cap.Set(VideoCaptureProperties.PosMsec, sec * 1000.0);
                    using (Mat frame = new Mat())
                    {
                        if (!Cap.Read(frame) || frame.Empty())
                        {
                            return;
                        }

                        bmp = BitmapConverter.ToBitmap(frame);
                    }
                }
            }
            catch (Exception ex)
            {
                bmp?.Dispose();
                ReportError("Failed to read a video frame.", ex);
                return;
            }

            Bitmap frameBitmap = bmp;
            bool posted = TryBeginInvoke(() =>
            {
                if ((generation >= 0 && generation != Volatile.Read(ref ProcessGeneration)) || picVideo == null || picVideo.IsDisposed)
                {
                    frameBitmap.Dispose();
                    return;
                }

                Image old = picVideo.Image;
                picVideo.Image = frameBitmap;
                old?.Dispose();
            });
            if (!posted)
            {
                frameBitmap.Dispose();
            }
        }

        private Bitmap CreateHeatmapBitmap(double[][] spectrogram, int count, int head, int targetW, int targetH)
        {
            if (spectrogram == null || count <= 0)
            {
                return null;
            }

            int width = count;
            int firstIndex = (head - count + spectrogram.Length) % spectrogram.Length;
            double[] firstCol = spectrogram[firstIndex];
            if (firstCol == null || firstCol.Length <= 0)
            {
                return null;
            }

            int height = firstCol.Length;
            double range = MaxDecibel - MinDecibel;
            using (Mat gray = new Mat(height, width, MatType.CV_8UC1))
            {
                byte[] grayData = new byte[height * width];
                for (int x = 0; x < width; x++)
                {
                    int srcX = (head - count + x + spectrogram.Length) % spectrogram.Length;
                    double[] col = spectrogram[srcX];
                    if (col == null)
                    {
                        continue;
                    }

                    for (int y = 0; y < height; y++)
                    {
                        double norm = (col[y] - MinDecibel) / range;
                        if (norm < 0)
                        {
                            norm = 0;
                        }

                        if (norm > 1)
                        {
                            norm = 1;
                        }

                        norm = Math.Pow(norm, 1.35);
                        grayData[(height - 1 - y) * width + x] = (byte)(norm * 255);
                    }
                }

                long step = gray.Step();
                if (step == width)
                {
                    Marshal.Copy(grayData, 0, gray.Data, grayData.Length);
                }
                else
                {
                    for (int row = 0; row < height; row++)
                    {
                        IntPtr rowPointer = new IntPtr(gray.Data.ToInt64() + row * step);
                        Marshal.Copy(grayData, row * width, rowPointer, width);
                    }
                }

                using (Mat color = new Mat())
                using (Mat resized = new Mat())
                {
                    Cv2.ApplyColorMap(gray, color, ColormapTypes.Turbo);
                    Cv2.Resize(color, resized, new OpenCvSharp.Size(targetW, targetH), 0, 0, InterpolationFlags.Cubic);
                    using (Bitmap heat = BitmapConverter.ToBitmap(resized))
                    {
                        return DrawHeatmapOverlay(heat, count, MinDecibel, MaxDecibel);
                    }
                }
            }
        }

        private Bitmap DrawHeatmapOverlay(Bitmap heatmap, int columnCount, double minDb, double maxDb)
        {
            int w = heatmap.Width;
            int h = heatmap.Height;
            Bitmap bmp = new Bitmap(w, h);
            using (Graphics g = Graphics.FromImage(bmp))
            using (Font axisFont = new Font("Tahoma", 8f))
            using (Pen gridPen = new Pen(Color.FromArgb(75, 255, 255, 255), 1f))
            using (Pen bandPen = new Pen(Color.FromArgb(130, 255, 255, 255), 1f))
            using (Brush textBrush = new SolidBrush(Color.White))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.FromArgb(11, 12, 25));
                int left = 54;
                int right = 72;
                int top = 10;
                int bottom = 26;
                Rectangle plot = new Rectangle(left, top, Math.Max(1, w - left - right), Math.Max(1, h - top - bottom));

                g.DrawImage(heatmap, plot);
                DrawFrequencyAxis(g, plot, axisFont, textBrush, gridPen, bandPen);
                DrawTimeAxis(g, plot, columnCount, axisFont, textBrush, gridPen);
                DrawColorLegend(g, new Rectangle(w - 58, top + 8, 14, plot.Height - 16), axisFont, minDb, maxDb);
                g.DrawRectangle(Pens.White, plot);
            }

            return bmp;
        }

        private void DrawFrequencyAxis(Graphics g, Rectangle plot, Font font, Brush textBrush, Pen gridPen, Pen bandPen)
        {
            foreach (int hz in HeatmapFrequencyTicks)
            {
                int y = FrequencyToY(hz, plot);
                g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                g.DrawString($"{hz} Hz", font, textBrush, 4, ClampLabelY(y, plot));
            }

            DrawBandLine(g, plot, 1, "Delta", font, textBrush, bandPen);
            DrawBandLine(g, plot, 4, "Theta", font, textBrush, bandPen);
            DrawBandLine(g, plot, 8, "Alpha", font, textBrush, bandPen);
            DrawBandLine(g, plot, 13, "Beta", font, textBrush, bandPen);
            DrawBandLine(g, plot, 30, "Gamma", font, textBrush, bandPen);
        }

        private void DrawBandLine(Graphics g, Rectangle plot, int hz, string label, Font font, Brush textBrush, Pen pen)
        {
            int y = FrequencyToY(hz, plot);
            g.DrawLine(pen, plot.Left, y, plot.Right, y);
            int labelY = ClampLabelY(y, plot);
            g.DrawString(label, font, textBrush, plot.Left + 5, labelY);
        }

        private void DrawTimeAxis(Graphics g, Rectangle plot, int columnCount, Font font, Brush textBrush, Pen gridPen)
        {
            double visibleSeconds = columnCount * Batch / (double)SamplingRate;
            if (visibleSeconds <= 0)
            {
                visibleSeconds = SegmentDuration;
            }

            foreach (int sec in HeatmapTimeTicks)
            {
                if (sec > visibleSeconds)
                {
                    continue;
                }

                double norm = sec / visibleSeconds;
                int x = plot.Left + (int)(norm * plot.Width);
                g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
                g.DrawString($"{sec}s", font, textBrush, x - 8, plot.Bottom + 5);
            }
        }

        private void DrawColorLegend(Graphics g, Rectangle legend, Font font, double minDb, double maxDb)
        {
            using (Brush panelBrush = new SolidBrush(Color.FromArgb(11, 12, 25)))
            using (Brush textBrush = new SolidBrush(Color.White))
            {
                g.FillRectangle(panelBrush, legend.Left - 10, legend.Top - 8, 70, legend.Height + 30);
                using (Bitmap grad = new Bitmap(1, legend.Height))
                {
                    for (int y = 0; y < legend.Height; y++)
                    {
                        double norm = y / (double)(legend.Height - 1);
                        Color c = TurboColor(norm);
                        grad.SetPixel(0, y, c);
                    }

                    g.DrawImage(grad, legend);
                }

                g.DrawRectangle(Pens.White, legend);
                float textX = legend.Right + 5;
                double midDb = (minDb + maxDb) / 2.0;
                g.DrawString($"{minDb:0}", font, textBrush, textX, legend.Top - 2);
                g.DrawString($"{midDb:0}", font, textBrush, textX, legend.Top + legend.Height / 2 - 6);
                g.DrawString($"{maxDb:0}", font, textBrush, textX, legend.Bottom - 12);
                g.DrawString("dB", font, textBrush, legend.Left - 2, legend.Bottom + 4);
            }
        }

        private static Color TurboColor(double x)
        {
            if (x < 0)
            {
                x = 0;
            }

            if (x > 1)
            {
                x = 1;
            }

            double r = 34.61 + x * (1172.33 + x * (-10793.56 + x * (33300.12 + x * (-38394.49 + x * 14825.05))));
            double g = 23.31 + x * (557.33 + x * (1225.33 + x * (-3574.96 + x * (1073.77 + x * 707.56))));
            double b = 27.2 + x * (3211.1 + x * (-15327.97 + x * (27814.0 + x * (-22569.18 + x * 6838.66))));
            return Color.FromArgb(ClampColor(r), ClampColor(g), ClampColor(b));
        }

        private static int ClampColor(double value)
        {
            if (value < 0)
            {
                return 0;
            }

            if (value > 255)
            {
                return 255;
            }

            return (int)value;
        }

        private static int ClampLabelY(int y, Rectangle plot)
        {
            int labelHeight = 13;
            if (y < plot.Top + 2)
            {
                return plot.Top + 2;
            }

            if (y > plot.Bottom - labelHeight)
            {
                return plot.Bottom - labelHeight;
            }

            return y - 7;
        }

        private static int FrequencyToY(int hz, Rectangle plot)
        {
            double norm = (hz - MinFrequency) / (double)(MaxFrequency - MinFrequency);
            if (norm < 0)
            {
                norm = 0;
            }

            if (norm > 1)
            {
                norm = 1;
            }

            return plot.Bottom - (int)(norm * plot.Height);
        }

        private void ClearHeatmap()
        {
            Action clear = () =>
            {
                if (picHeatmap == null || picHeatmap.IsDisposed)
                {
                    return;
                }

                Image old = picHeatmap.Image;
                picHeatmap.Image = null;
                old?.Dispose();
            };
            if (InvokeRequired)
            {
                TryBeginInvoke(clear);
            }
            else
            {
                clear();
            }
        }

        private bool TryBeginInvoke(Action action)
        {
            if (action == null || closing || IsDisposed || Disposing || !IsHandleCreated)
            {
                return false;
            }

            try
            {
                BeginInvoke(action);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private void ReportError(string context, Exception ex)
        {
            if (ex == null)
            {
                return;
            }

            string key = context + "|" + ex.GetType().FullName + "|" + ex.Message;
            lock (ErrorLock)
            {
                if (!ReportedErrors.Add(key))
                {
                    return;
                }
            }

            Action show = () =>
            {
                if (!IsDisposed && !Disposing)
                {
                    MessageBox.Show(this, context + Environment.NewLine + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            TryBeginInvoke(show);
        }
    }
}
