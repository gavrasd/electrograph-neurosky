using System;

namespace EGNS
{
    internal sealed class ArtifactDetector
    {
        private const int MaxStrength = 255;
        private readonly int warmupCount;
        private readonly int minCandidate;
        private readonly int maxCandidate;
        private readonly int releaseCount;
        private readonly int maxPeakDelay;
        private readonly int refractoryCount;
        private readonly int recoveryCount;
        private readonly int broadWidthCount;
        private readonly double baseAlpha;
        private readonly double noiseAlpha;
        private readonly double recoveryBaseAlpha;
        private readonly double recoveryNoiseAlpha;
        private readonly double[] trace;
        private bool initialized;
        private bool active;
        private double baseline;
        private double noise;
        private double candidateThreshold;
        private double peak;
        private double onsetSlope;
        private double previous;
        private int warmupLeft;
        private int candidateLength;
        private int peakAt;
        private int releaseRun;
        private int refractoryLeft;
        private int recoveryLeft;

        public ArtifactDetector(int sampleRate)
        {
            int rate = Math.Max(1, sampleRate);
            warmupCount = Math.Max(1, rate / 2);
            minCandidate = Math.Max(1, rate * 90 / 1000);
            maxCandidate = Math.Max(1, rate * 350 / 1000);
            releaseCount = Math.Max(1, rate * 30 / 1000);
            maxPeakDelay = Math.Max(1, rate * 180 / 1000);
            refractoryCount = Math.Max(1, rate * 550 / 1000);
            recoveryCount = Math.Max(1, rate * 500 / 1000);
            broadWidthCount = Math.Max(1, rate * 55 / 1000);
            baseAlpha = 1.0 - Math.Exp(-1.0 / (rate * 0.75));
            noiseAlpha = 1.0 - Math.Exp(-1.0 / (rate * 2.0));
            recoveryBaseAlpha = 1.0 - Math.Exp(-1.0 / (rate * 0.15));
            recoveryNoiseAlpha = 1.0 - Math.Exp(-1.0 / (rate * 0.75));
            trace = new double[maxCandidate];
            Reset();
        }

        public void Reset()
        {
            initialized = false;
            active = false;
            baseline = 0.0;
            noise = 20.0;
            candidateThreshold = 0.0;
            peak = 0.0;
            onsetSlope = 0.0;
            previous = 0.0;
            warmupLeft = warmupCount;
            candidateLength = 0;
            peakAt = 0;
            releaseRun = 0;
            refractoryLeft = 0;
            recoveryLeft = 0;
        }

        public bool Process(short value, bool signalOk, out int strength)
        {
            strength = 0;
            double sample = value;
            if (!initialized)
            {
                initialized = true;
                baseline = sample;
                previous = sample;
                noise = 20.0;
                warmupLeft = warmupCount;
                return false;
            }

            double slope = Math.Abs(sample - previous);
            previous = sample;
            if (!signalOk)
            {
                StartRecovery();
                warmupLeft = 0;
                Recover(sample);
                return false;
            }

            if (recoveryLeft > 0)
            {
                Recover(sample);
                recoveryLeft--;
                return false;
            }

            double centered = sample - baseline;
            double absolute = Math.Abs(centered);
            if (!active)
                Adapt(centered, absolute);
            if (warmupLeft > 0)
            {
                warmupLeft--;
                return false;
            }

            if (refractoryLeft > 0)
            {
                refractoryLeft--;
                return false;
            }

            double threshold = Math.Max(110.0, noise * 7.0);
            if (!active)
            {
                if (absolute < threshold)
                    return false;
                double minSlope = Math.Max(8.0, threshold * 0.08);
                if (slope < minSlope)
                    return false;
                active = true;
                candidateThreshold = threshold;
                peak = absolute;
                onsetSlope = slope;
                candidateLength = 1;
                peakAt = 1;
                releaseRun = 0;
                trace[0] = centered;
                return false;
            }

            if (candidateLength < trace.Length)
                trace[candidateLength] = centered;
            candidateLength++;
            if (absolute > peak)
            {
                peak = absolute;
                peakAt = candidateLength;
            }

            if (absolute <= candidateThreshold * 0.35)
                releaseRun++;
            else
                releaseRun = 0;
            bool released = releaseRun >= releaseCount;
            bool timedOut = candidateLength >= maxCandidate;
            if (!released && !timedOut)
                return false;
            double eventPeak = peak;
            double thresholdUsed = candidateThreshold;
            double startSlope = onsetSlope;
            int duration = candidateLength;
            int eventPeakAt = peakAt;
            bool basic = duration >= minCandidate && eventPeakAt <= maxPeakDelay && startSlope >= Math.Max(8.0, thresholdUsed * 0.08);
            bool accepted = false;
            if (timedOut && !released)
            {
                if (basic && eventPeak >= thresholdUsed * 1.60)
                {
                    double opposite = GetOpposite(duration, eventPeakAt);
                    accepted = opposite >= thresholdUsed * 0.65 || absolute <= eventPeak * 0.35;
                }

                ClearCandidate();
                if (accepted)
                {
                    refractoryLeft = refractoryCount;
                    strength = GetStrength(eventPeak, thresholdUsed);
                    return true;
                }

                if (absolute >= thresholdUsed)
                    StartRecovery();
                else
                    refractoryLeft = refractoryCount;
                return false;
            }

            if (basic)
            {
                accepted = eventPeak >= thresholdUsed * 1.30;
                if (!accepted && eventPeak >= thresholdUsed * 1.05)
                {
                    int width;
                    double mean;
                    GetWidthMean(duration, eventPeakAt, thresholdUsed, out width, out mean);
                    accepted = width >= broadWidthCount && mean >= thresholdUsed * 0.60;
                }
            }

            ClearCandidate();
            refractoryLeft = refractoryCount;
            if (!accepted)
                return false;
            strength = GetStrength(eventPeak, thresholdUsed);
            return true;
        }

        private double GetOpposite(int count, int eventPeakAt)
        {
            int peakIndex = Math.Max(0, Math.Min(count - 1, eventPeakAt - 1));
            double sign = trace[peakIndex] >= 0.0 ? 1.0 : -1.0;
            double opposite = 0.0;
            for (int i = peakIndex + 1; i < count; i++)
            {
                double value = -sign * trace[i];
                if (value > opposite)
                    opposite = value;
            }

            return opposite;
        }

        private void GetWidthMean(int count, int eventPeakAt, double threshold, out int width, out double mean)
        {
            int peakIndex = Math.Max(0, Math.Min(count - 1, eventPeakAt - 1));
            double half = threshold * 0.5;
            int left = peakIndex;
            int right = peakIndex;
            double sum = 0.0;
            while (left > 0 && Math.Abs(trace[left - 1]) >= half)
                left--;
            while (right + 1 < count && Math.Abs(trace[right + 1]) >= half)
                right++;
            width = right - left + 1;
            for (int i = 0; i < count; i++)
                sum += Math.Abs(trace[i]);
            mean = sum / count;
        }

        private static int GetStrength(double peak, double threshold)
        {
            double ratio = Math.Max(1.0, peak / Math.Max(1.0, threshold));
            double normalized = Math.Max(0.0, Math.Min(1.0, Math.Log(ratio, 2.0) / 2.0));
            const int minStrength = 32;
            return Math.Max(minStrength, Math.Min(MaxStrength, minStrength + (int)Math.Round(normalized * (MaxStrength - minStrength), MidpointRounding.AwayFromZero)));
        }

        private void Adapt(double centered, double absolute)
        {
            Adapt(centered, absolute, baseAlpha, noiseAlpha);
        }

        private void Adapt(double centered, double absolute, double baselineRate, double envelopeRate)
        {
            baseline += baselineRate * centered;
            double limited = Math.Min(absolute, Math.Max(40.0, noise * 2.5));
            noise += envelopeRate * (limited - noise);
        }

        private void StartRecovery()
        {
            ClearCandidate();
            refractoryLeft = 0;
            recoveryLeft = recoveryCount;
        }

        private void Recover(double sample)
        {
            double centered = sample - baseline;
            Adapt(centered, Math.Abs(centered), recoveryBaseAlpha, recoveryNoiseAlpha);
        }

        private void ClearCandidate()
        {
            active = false;
            candidateThreshold = 0.0;
            peak = 0.0;
            onsetSlope = 0.0;
            candidateLength = 0;
            peakAt = 0;
            releaseRun = 0;
        }
    }
}
