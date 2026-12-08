using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace EGNS
{
    internal enum EventSource
    {
        Software,
        Device,
        Legacy
    }

    internal sealed class ArtifactEvent
    {
        public int Index { get; set; }

        public int Strength { get; set; }

        public int Signal { get; set; }

        public EventSource Source { get; set; }

        public string Version { get; set; }

        public double Time => Index / (double)Recording.Rate;
    }

    internal struct Sense
    {
        public int Index;
        public int Attention;
        public int Meditation;
    }

    internal sealed class Recording
    {
        public const int Rate = 512;
        public const string DetectorVersion = "ArtifactDetector-1";
        public readonly List<int> Raw = new List<int>();
        public readonly List<int> Signal = new List<int>();
        public readonly List<Sense> Senses = new List<Sense>();
        public readonly List<ArtifactEvent> Events = new List<ArtifactEvent>();

        public bool Exact { get; private set; }

        public bool Complete { get; private set; }

        public int KnownSignal { get; private set; }

        public static Recording Read(string path, CancellationToken token = default(CancellationToken))
        {
            Recording data = new Recording();
            int attention = 0;
            int meditation = 0;
            int lineNumber = 0;
            foreach (string line in File.ReadLines(path))
            {
                token.ThrowIfCancellationRequested();
                lineNumber++;
                string text = line.Trim().TrimStart('\uFEFF');
                if (text.Length == 0)
                    continue;
                string[] cells = text.Split(text.IndexOf(';') >= 0 ? ';' : ',');
                for (int i = 0; i < cells.Length; i++)
                    cells[i] = cells[i].Trim();
                if (cells[0] == "#EGNS")
                {
                    if (data.Raw.Count != 0 || cells.Length != 4 || cells[1] != "2" || cells[2] != Rate.ToString(CultureInfo.InvariantCulture))
                        throw new InvalidDataException("Unsupported EGNS format or sample rate.");
                    data.Exact = true;
                    continue;
                }

                if (cells[0] == "#End")
                {
                    if (cells.Length != 2 || Parse(cells[1], 0, int.MaxValue) != data.Raw.Count)
                        throw new InvalidDataException("The recorded sample count is inconsistent.");
                    data.Complete = true;
                    continue;
                }

                if (cells[0] == "Event")
                {
                    if (!data.Exact || data.Complete || cells.Length != 7)
                        throw new InvalidDataException("Invalid event row at line " + lineNumber + ".");
                    int index = Parse(cells[1], 0, data.Raw.Count - 1);
                    double time;
                    EventSource source;
                    if (!double.TryParse(cells[2], NumberStyles.Float, CultureInfo.InvariantCulture, out time) || double.IsNaN(time) || double.IsInfinity(time) || Math.Abs(time - index / (double)Rate) > 0.000000001 || !Enum.TryParse(cells[4], out source) || (source != EventSource.Software && source != EventSource.Device))
                        throw new InvalidDataException("Invalid event time or source at line " + lineNumber + ".");
                    data.Events.Add(new ArtifactEvent { Index = index, Strength = Parse(cells[3], 1, 255), Source = source, Signal = Parse(cells[5], -1, 255), Version = cells[6] });
                    continue;
                }

                int raw;
                if (!int.TryParse(cells[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out raw))
                {
                    if (text.StartsWith("#", StringComparison.Ordinal) || data.Raw.Count == 0)
                        continue;
                    throw new InvalidDataException("Invalid EEG row at line " + lineNumber + ".");
                }

                if (data.Complete || raw < short.MinValue || raw > short.MaxValue)
                    throw new InvalidDataException("Invalid EEG sample at line " + lineNumber + ".");
                int at = data.Raw.Count;
                int signal = data.Exact && cells.Length > 4 ? Parse(cells[4], -1, 255) : -1;
                data.Raw.Add(raw);
                data.Signal.Add(signal);
                if (signal >= 0)
                    data.KnownSignal++;
                bool hasSense = false;
                if (cells.Length > 1 && cells[1].Length > 0)
                {
                    attention = Parse(cells[1], 0, 100);
                    hasSense = true;
                }

                if (cells.Length > 2 && cells[2].Length > 0)
                {
                    meditation = Parse(cells[2], 0, 100);
                    hasSense = true;
                }

                if (hasSense)
                    data.Senses.Add(new Sense { Index = at, Attention = attention, Meditation = meditation });
                if (!data.Exact && cells.Length > 3 && cells[3].Length > 0)
                {
                    int strength = Parse(cells[3], 0, 255);
                    if (strength >= 50)
                        data.Events.Add(new ArtifactEvent { Index = at, Strength = strength, Signal = -1, Source = EventSource.Legacy, Version = "unknown" });
                }
            }

            if (data.Raw.Count == 0)
                throw new InvalidDataException("The file contains no EEG samples.");
            data.Events.Sort((a, b) => a.Index.CompareTo(b.Index));
            return data;
        }

        private static int Parse(string text, int min, int max)
        {
            int value;
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) || value < min || value > max)
                throw new InvalidDataException("Invalid numeric value: " + text);
            return value;
        }

        public List<ArtifactEvent> Detect(CancellationToken token = default(CancellationToken))
        {
            ArtifactDetector detector = new ArtifactDetector(Rate);
            List<ArtifactEvent> events = new List<ArtifactEvent>();
            for (int i = 0; i < Raw.Count; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                int strength;
                if (detector.Process((short)Raw[i], Signal[i] <= 0, out strength))
                    events.Add(new ArtifactEvent { Index = i, Strength = strength, Signal = Signal[i], Source = EventSource.Software, Version = DetectorVersion });
            }

            return events;
        }

        public static void Export(string path, IEnumerable<ArtifactEvent> events)
        {
            using (StreamWriter writer = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                writer.WriteLine("SampleIndex;TimeSeconds;Strength;Source;Signal;Detector;Timing");
                foreach (ArtifactEvent item in events)
                    writer.WriteLine(Fields(item) + ";" + (item.Source == EventSource.Legacy ? "second-summary" : item.Source == EventSource.Device ? "received-at-sample" : "decision-sample"));
            }
        }

        internal static string Fields(ArtifactEvent item)
        {
            return item.Index.ToString(CultureInfo.InvariantCulture) + ";" + item.Time.ToString("0.000000000", CultureInfo.InvariantCulture) + ";" + item.Strength.ToString(CultureInfo.InvariantCulture) + ";" + item.Source + ";" + item.Signal.ToString(CultureInfo.InvariantCulture) + ";" + item.Version;
        }
    }

    internal sealed class Recorder : IDisposable
    {
        private readonly StreamWriter writer;
        private bool disposed;

        public int Count { get; private set; }

        public Recorder(string path)
        {
            writer = new StreamWriter(path, false, new UTF8Encoding(true), 65536);
            writer.WriteLine("Raw;Attention;Meditation;Artifact;Signal");
            writer.WriteLine("#EGNS;2;512;" + Recording.DetectorVersion);
            writer.WriteLine("#Events;SampleIndex;TimeSeconds;Strength;Source;Signal;Detector");
        }

        public void Sample(short raw, int attention, int meditation, int signal)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(Recorder));
            if (Count == int.MaxValue)
                throw new InvalidOperationException("The recording reached the supported sample limit.");
            bool includeSense = Count % Recording.Rate == 0;
            writer.Write(raw.ToString(CultureInfo.InvariantCulture));
            writer.Write(';');
            if (includeSense)
                writer.Write(attention.ToString(CultureInfo.InvariantCulture));
            writer.Write(';');
            if (includeSense)
                writer.Write(meditation.ToString(CultureInfo.InvariantCulture));
            writer.Write(";;");
            writer.WriteLine(signal.ToString(CultureInfo.InvariantCulture));
            Count++;
        }

        public void Event(int strength, EventSource source, int signal)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(Recorder));
            if (Count == 0)
                return;
            if (strength < 1 || strength > 255 || (source != EventSource.Software && source != EventSource.Device))
                throw new ArgumentOutOfRangeException(nameof(strength));
            ArtifactEvent item = new ArtifactEvent
            {
                Index = Count - 1,
                Strength = strength,
                Signal = signal,
                Source = source,
                Version = source == EventSource.Software ? Recording.DetectorVersion : "device"
            };
            writer.WriteLine("Event;" + Recording.Fields(item));
        }

        public void Flush()
        {
            writer.Flush();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                writer.WriteLine("#End;" + Count.ToString(CultureInfo.InvariantCulture));
            }
            finally
            {
                writer.Dispose();
            }
        }
    }
}
