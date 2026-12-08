using System;
using System.Globalization;
using System.Drawing;
using System.Collections.Generic;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;
using Guna.UI2.WinForms;

namespace EGNS
{
    internal static class ChartHelper
    {
        public static void ConfigureSenseLabels(params Label[] labels)
        {
            EventHandler resize = (sender, e) => FitSenseLabels(labels);
            foreach (Label label in labels)
            {
                label.SizeChanged += resize;
                label.Disposed -= DisposeSenseFont;
                label.Disposed += DisposeSenseFont;
            }

            FitSenseLabels(labels);
        }

        private static void FitSenseLabels(Label[] labels)
        {
            foreach (Label label in labels)
            {
                if (label == null || label.IsDisposed || label.Width <= 0 || label.Height <= 0)
                    return;
            }

            float size = 8.25F;
            while (size > 4F && !LabelsFit(labels, size))
                size -= 0.25F;
            foreach (Label label in labels)
            {
                if (Math.Abs(label.Font.SizeInPoints - size) < 0.01F)
                    continue;
                Font previous = label.Font;
                label.Font = new Font(previous.FontFamily, size, previous.Style, GraphicsUnit.Point);
                previous.Dispose();
            }
        }

        private static bool LabelsFit(Label[] labels, float size)
        {
            foreach (Label label in labels)
            {
                using (Font font = new Font(label.Font.FontFamily, size, label.Font.Style, GraphicsUnit.Point))
                {
                    Size measured = TextRenderer.MeasureText(label.Text, font, Size.Empty, TextFormatFlags.SingleLine);
                    if (measured.Width > label.Width || measured.Height > label.Height)
                        return false;
                }
            }

            return true;
        }

        private static void DisposeSenseFont(object sender, EventArgs e)
        {
            Label label = sender as Label;
            if (label != null)
                label.Font.Dispose();
        }

        public static void ConfigureSenseBars(Guna2VProgressBar attention, Guna2VProgressBar meditation, Guna2ProgressBar artifact, int eSenseMaximum, int artifactStrengthMaximum)
        {
            if (attention != null && !attention.IsDisposed)
            {
                attention.Minimum = 0;
                attention.Maximum = eSenseMaximum;
                attention.Value = 0;
            }

            if (meditation != null && !meditation.IsDisposed)
            {
                meditation.Minimum = 0;
                meditation.Maximum = eSenseMaximum;
                meditation.Value = 0;
            }

            if (artifact != null && !artifact.IsDisposed)
            {
                artifact.Minimum = 0;
                artifact.Maximum = artifactStrengthMaximum;
                artifact.ShowPercentage = false;
                artifact.TextMode = Guna.UI2.WinForms.Enums.ProgressBarTextMode.Value;
                artifact.Value = 0;
            }
        }

        public static void SetBackground(Color background, Chart rmsChart, params Chart[] charts)
        {
            if (charts == null)
            {
                return;
            }

            foreach (Chart chart in charts)
            {
                if (chart == null || chart.IsDisposed)
                {
                    continue;
                }

                chart.BackColor = background;
                chart.BackSecondaryColor = background;
                if (ReferenceEquals(chart, rmsChart))
                {
                    chart.BorderlineColor = background;
                    chart.BorderlineDashStyle = ChartDashStyle.NotSet;
                    chart.BorderlineWidth = 0;
                    chart.BorderSkin.BackColor = background;
                    chart.BorderSkin.PageColor = background;
                    chart.BorderSkin.SkinStyle = BorderSkinStyle.None;
                }
                else
                {
                    chart.BorderlineColor = background;
                    chart.BorderlineDashStyle = ChartDashStyle.NotSet;
                }

                foreach (ChartArea area in chart.ChartAreas)
                {
                    area.BackColor = background;
                    area.BackSecondaryColor = background;
                    area.BorderColor = background;
                    area.ShadowColor = Color.Transparent;
                    if (ReferenceEquals(chart, rmsChart))
                    {
                        area.BorderDashStyle = ChartDashStyle.NotSet;
                        area.BorderWidth = 0;
                    }
                }

                foreach (Legend legend in chart.Legends)
                {
                    legend.BackColor = background;
                    legend.BackSecondaryColor = background;
                    legend.BorderColor = background;
                    legend.ShadowColor = Color.Transparent;
                }
            }
        }

        public static void AddSecondAxisLabel(Axis axis, int second, double from, double to)
        {
            if (axis == null)
            {
                return;
            }

            axis.CustomLabels.Add(new CustomLabel(from, to, second.ToString(CultureInfo.InvariantCulture), 0, LabelMarkStyle.None));
        }

        public static string FormatStatisticValue(int value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        public static void ResetYAxis(Chart chart)
        {
            if (chart == null || chart.IsDisposed || chart.ChartAreas.Count == 0)
            {
                return;
            }

            chart.ChartAreas[0].AxisY.Minimum = double.NaN;
            chart.ChartAreas[0].AxisY.Maximum = double.NaN;
        }

        public static void UpdateRobustYAxis(Chart chart, bool powerMode)
        {
            if (chart == null || chart.IsDisposed || chart.ChartAreas.Count == 0 || chart.Series.Count == 0)
            {
                return;
            }

            const int minimumPointCount = 16;
            const double lowerQuantile = 0.02;
            const double upperQuantile = 0.98;
            const double paddingFraction = 0.15;
            DataPointCollection points = chart.Series[0].Points;
            ChartArea area = chart.ChartAreas[0];
            if (points.Count < minimumPointCount)
            {
                area.AxisY.Minimum = double.NaN;
                area.AxisY.Maximum = double.NaN;
                return;
            }

            double[] values = new double[points.Count];
            int validCount = 0;
            for (int i = 0; i < points.Count; i++)
            {
                DataPoint point = points[i];
                if (point == null || point.YValues == null || point.YValues.Length == 0)
                {
                    continue;
                }

                double value = point.YValues[0];
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    continue;
                }

                values[validCount++] = value;
            }

            if (validCount < minimumPointCount)
            {
                area.AxisY.Minimum = double.NaN;
                area.AxisY.Maximum = double.NaN;
                return;
            }

            Array.Sort(values, 0, validCount);
            int lowerIndex = (int)Math.Floor((validCount - 1) * lowerQuantile);
            int upperIndex = (int)Math.Ceiling((validCount - 1) * upperQuantile);
            lowerIndex = Math.Max(0, Math.Min(validCount - 1, lowerIndex));
            upperIndex = Math.Max(lowerIndex, Math.Min(validCount - 1, upperIndex));
            double lower = values[lowerIndex];
            double upper = values[upperIndex];
            double span = upper - lower;
            if (!(span > 1e-12))
            {
                double center = (lower + upper) * 0.5;
                span = Math.Max(1.0, Math.Abs(center) * 0.10);
                lower = center - span * 0.5;
                upper = center + span * 0.5;
            }

            double padding = Math.Max(span * paddingFraction, Math.Max(Math.Abs(lower), Math.Abs(upper)) * 0.01 + 1e-9);
            double minimum = lower - padding;
            double maximum = upper + padding;
            if (powerMode && minimum < 0.0)
            {
                minimum = 0.0;
            }

            if (!(maximum > minimum))
            {
                maximum = minimum + Math.Max(1.0, Math.Abs(minimum) * 0.10);
            }

            area.AxisY.Minimum = minimum;
            area.AxisY.Maximum = maximum;
        }

        public static void UpdateRmsYAxis(Chart chart)
        {
            if (chart == null || chart.IsDisposed || chart.ChartAreas.Count == 0 || chart.Series.Count == 0)
            {
                return;
            }

            double maximum = 0.0;
            foreach (DataPoint point in chart.Series[0].Points)
            {
                if (point == null || point.YValues == null || point.YValues.Length == 0)
                {
                    continue;
                }

                double value = point.YValues[0];
                if (!double.IsNaN(value) && !double.IsInfinity(value))
                {
                    maximum = Math.Max(maximum, value);
                }
            }

            ChartArea area = chart.ChartAreas[0];
            area.AxisY.Minimum = 0.0;
            area.AxisY.Maximum = maximum > 0.0 ? Math.Max(1.0, Math.Ceiling(maximum * 1.18)) : 1.0;
        }

        public static void ScrollRmsToLatest(Chart chart, double latestSecond, int segmentDuration, int visibleSeconds)
        {
            if (chart == null || chart.IsDisposed || chart.ChartAreas.Count == 0)
            {
                return;
            }

            ChartArea area = chart.ChartAreas[0];
            double maximumStart = Math.Max(0.5, segmentDuration + 0.5 - visibleSeconds);
            double desiredStart = Math.Max(0.5, latestSecond - visibleSeconds + 0.5);
            area.AxisX.ScaleView.Position = Math.Min(maximumStart, desiredStart);
        }

        public static void AddArtifactMarker(Chart chart, IList<StripLine> markers, bool markersEnabled, double timeSeconds)
        {
            if (chart == null || chart.IsDisposed || chart.ChartAreas.Count == 0 || markers == null)
            {
                return;
            }

            ChartArea area = chart.ChartAreas[0];
            foreach (StripLine existing in markers)
            {
                if (Math.Abs(existing.IntervalOffset - timeSeconds) < 1e-9 && existing.BorderColor == Color.Red)
                {
                    return;
                }
            }

            StripLine marker = new StripLine
            {
                Interval = 0.0,
                IntervalOffset = timeSeconds,
                StripWidth = 0.0,
                BorderColor = Color.Red,
                BorderWidth = 2,
                BorderDashStyle = ChartDashStyle.Solid
            };
            markers.Add(marker);
            if (markersEnabled)
            {
                area.AxisX.StripLines.Add(marker);
            }
        }

        public static void SetArtifactMarkersVisible(Chart chart, IEnumerable<StripLine> markers, bool visible)
        {
            if (chart == null || chart.IsDisposed || chart.ChartAreas.Count == 0 || markers == null)
            {
                return;
            }

            var stripLines = chart.ChartAreas[0].AxisX.StripLines;
            foreach (StripLine marker in markers)
            {
                if (visible)
                {
                    stripLines.Add(marker);
                }
                else
                {
                    stripLines.Remove(marker);
                }
            }

            chart.Invalidate();
        }

        public static void RegisterZoomHandlers(MouseEventHandler handler, bool enableChart, params Chart[] charts)
        {
            if (handler == null || charts == null)
            {
                return;
            }

            foreach (Chart chart in charts)
            {
                if (chart == null || chart.IsDisposed)
                {
                    continue;
                }

                if (enableChart)
                {
                    chart.Enabled = true;
                }

                chart.MouseClick -= handler;
                chart.MouseClick += handler;
                chart.Cursor = System.Windows.Forms.Cursors.Hand;
            }
        }

        public static void UnregisterZoomHandlers(MouseEventHandler handler, params Chart[] charts)
        {
            if (handler == null || charts == null)
            {
                return;
            }

            foreach (Chart chart in charts)
            {
                if (chart == null)
                {
                    continue;
                }

                chart.MouseClick -= handler;
            }
        }

        public static void OpenEnlargedChart(System.Windows.Forms.Form owner, object sender, System.Windows.Forms.MouseEventArgs e, Func<Chart, string> titleProvider, int refreshIntervalMilliseconds)
        {
            if (e == null || e.Button != System.Windows.Forms.MouseButtons.Left)
            {
                return;
            }

            Chart chart = sender as Chart;
            if (chart == null || chart.IsDisposed || titleProvider == null)
            {
                return;
            }

            EnlargedChartForm enlargedWindow = new EnlargedChartForm(chart, titleProvider(chart), refreshIntervalMilliseconds);
            enlargedWindow.Show(owner);
        }
    }
}
