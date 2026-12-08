using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;

namespace EGNS
{
    internal sealed class EnlargedChartForm : Form
    {
        private readonly Chart sourceChart;
        private readonly Chart enlargedChart;
        private readonly System.Windows.Forms.Timer refreshTimer;
        private readonly bool synchronizeYAxisRange;

        public EnlargedChartForm(Chart source, string windowTitle, int refreshIntervalMilliseconds)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            sourceChart = source;
            synchronizeYAxisRange = string.Equals(windowTitle, "Raw Window", StringComparison.Ordinal);
            Text = windowTitle;
            StartPosition = FormStartPosition.Manual;
            Size = new System.Drawing.Size(1100, 700);
            MinimumSize = new System.Drawing.Size(640, 400);
            ShowIcon = false;
            KeyPreview = true;
            enlargedChart = new Chart
            {
                Dock = DockStyle.Fill
            };
            Controls.Add(enlargedChart);
            ReloadChart();
            refreshTimer = new System.Windows.Forms.Timer
            {
                Interval = refreshIntervalMilliseconds
            };
            refreshTimer.Tick += refreshTimer_Tick;
            refreshTimer.Start();
            KeyDown += EnlargedChartForm_KeyDown;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            CenterOnOwner();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            refreshTimer.Stop();
            refreshTimer.Tick -= refreshTimer_Tick;
            refreshTimer.Dispose();
            KeyDown -= EnlargedChartForm_KeyDown;
            enlargedChart.Dispose();
            base.OnFormClosed(e);
        }

        private void CenterOnOwner()
        {
            Form owner = Owner;
            Rectangle workingArea;
            int left;
            int top;
            if (owner != null && !owner.IsDisposed && !owner.Disposing)
            {
                workingArea = Screen.FromControl(owner).WorkingArea;
                left = owner.Left + (owner.Width - Width) / 2;
                top = owner.Top + (owner.Height - Height) / 2;
            }
            else
            {
                workingArea = Screen.FromControl(this).WorkingArea;
                left = workingArea.Left + (workingArea.Width - Width) / 2;
                top = workingArea.Top + (workingArea.Height - Height) / 2;
            }

            int maximumLeft = Math.Max(workingArea.Left, workingArea.Right - Width);
            int maximumTop = Math.Max(workingArea.Top, workingArea.Bottom - Height);
            left = Math.Max(workingArea.Left, Math.Min(left, maximumLeft));
            top = Math.Max(workingArea.Top, Math.Min(top, maximumTop));
            Location = new System.Drawing.Point(left, top);
        }

        private void EnlargedChartForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        }

        private void refreshTimer_Tick(object sender, EventArgs e)
        {
            if (sourceChart.IsDisposed || sourceChart.Disposing)
            {
                Close();
                return;
            }

            if (enlargedChart.Series.Count != sourceChart.Series.Count || enlargedChart.ChartAreas.Count != sourceChart.ChartAreas.Count)
            {
                ReloadChart();
                return;
            }

            bool appearanceChanged = SynchronizeAppearance(false);
            bool pointsChanged = SynchronizePoints();
            if (appearanceChanged || pointsChanged)
            {
                enlargedChart.Invalidate();
            }
        }

        private void ReloadChart()
        {
            enlargedChart.SuspendLayout();
            try
            {
                enlargedChart.Series.Clear();
                enlargedChart.ChartAreas.Clear();
                enlargedChart.Legends.Clear();
                enlargedChart.Titles.Clear();
                enlargedChart.Annotations.Clear();
                using (MemoryStream stream = new MemoryStream())
                {
                    SerializationContents originalContent = sourceChart.Serializer.Content;
                    try
                    {
                        sourceChart.Serializer.Content = SerializationContents.All;
                        sourceChart.Serializer.Save(stream);
                    }
                    finally
                    {
                        sourceChart.Serializer.Content = originalContent;
                    }

                    stream.Position = 0;
                    enlargedChart.Serializer.Content = SerializationContents.All;
                    enlargedChart.Serializer.Load(stream);
                }

                enlargedChart.Dock = DockStyle.Fill;
                enlargedChart.Cursor = Cursors.Default;
                SynchronizeAppearance(true);
                ConfigureCompactLegend();
            }
            finally
            {
                enlargedChart.ResumeLayout(false);
            }

            enlargedChart.Invalidate();
        }

        private void ConfigureCompactLegend()
        {
            foreach (Legend legend in enlargedChart.Legends)
            {
                legend.Enabled = false;
            }
        }

        private bool SynchronizeAppearance(bool force)
        {
            bool changed = false;
            if (force || enlargedChart.BackColor != sourceChart.BackColor)
            {
                enlargedChart.BackColor = sourceChart.BackColor;
                changed = true;
            }

            if (force || enlargedChart.BackSecondaryColor != sourceChart.BackSecondaryColor)
            {
                enlargedChart.BackSecondaryColor = sourceChart.BackSecondaryColor;
                changed = true;
            }

            if (force || enlargedChart.BorderlineColor != sourceChart.BorderlineColor)
            {
                enlargedChart.BorderlineColor = sourceChart.BorderlineColor;
                changed = true;
            }

            if (force || enlargedChart.BorderlineDashStyle != sourceChart.BorderlineDashStyle)
            {
                enlargedChart.BorderlineDashStyle = sourceChart.BorderlineDashStyle;
                changed = true;
            }

            if (force || enlargedChart.AntiAliasing != sourceChart.AntiAliasing)
            {
                enlargedChart.AntiAliasing = sourceChart.AntiAliasing;
                changed = true;
            }

            if (force || enlargedChart.TextAntiAliasingQuality != sourceChart.TextAntiAliasingQuality)
            {
                enlargedChart.TextAntiAliasingQuality = sourceChart.TextAntiAliasingQuality;
                changed = true;
            }

            int areaCount = Math.Min(sourceChart.ChartAreas.Count, enlargedChart.ChartAreas.Count);
            for (int i = 0; i < areaCount; i++)
            {
                ChartArea sourceArea = sourceChart.ChartAreas[i];
                ChartArea targetArea = enlargedChart.ChartAreas[i];
                if (force || targetArea.BackColor != sourceArea.BackColor)
                {
                    targetArea.BackColor = sourceArea.BackColor;
                    changed = true;
                }

                if (force || targetArea.BackSecondaryColor != sourceArea.BackSecondaryColor)
                {
                    targetArea.BackSecondaryColor = sourceArea.BackSecondaryColor;
                    changed = true;
                }

                if (force || targetArea.BorderColor != sourceArea.BorderColor)
                {
                    targetArea.BorderColor = sourceArea.BorderColor;
                    changed = true;
                }

                if (force || targetArea.ShadowColor != sourceArea.ShadowColor)
                {
                    targetArea.ShadowColor = sourceArea.ShadowColor;
                    changed = true;
                }

                if (force || targetArea.AxisX.Title != sourceArea.AxisX.Title)
                {
                    targetArea.AxisX.Title = sourceArea.AxisX.Title;
                    changed = true;
                }

                if (force || targetArea.AxisY.Title != sourceArea.AxisY.Title)
                {
                    targetArea.AxisY.Title = sourceArea.AxisY.Title;
                    changed = true;
                }

                if (synchronizeYAxisRange)
                {
                    if (force || DoubleDiffers(targetArea.AxisY.Minimum, sourceArea.AxisY.Minimum))
                    {
                        targetArea.AxisY.Minimum = sourceArea.AxisY.Minimum;
                        changed = true;
                    }

                    if (force || DoubleDiffers(targetArea.AxisY.Maximum, sourceArea.AxisY.Maximum))
                    {
                        targetArea.AxisY.Maximum = sourceArea.AxisY.Maximum;
                        changed = true;
                    }
                }

                if (force || DoubleDiffers(targetArea.AxisX.Minimum, sourceArea.AxisX.Minimum))
                {
                    targetArea.AxisX.Minimum = sourceArea.AxisX.Minimum;
                    changed = true;
                }

                if (force || DoubleDiffers(targetArea.AxisX.Maximum, sourceArea.AxisX.Maximum))
                {
                    targetArea.AxisX.Maximum = sourceArea.AxisX.Maximum;
                    changed = true;
                }

                if (force || DoubleDiffers(targetArea.AxisX.Interval, sourceArea.AxisX.Interval))
                {
                    targetArea.AxisX.Interval = sourceArea.AxisX.Interval;
                    changed = true;
                }

                if (force || targetArea.AxisX.LabelStyle.Format != sourceArea.AxisX.LabelStyle.Format)
                {
                    targetArea.AxisX.LabelStyle.Format = sourceArea.AxisX.LabelStyle.Format;
                    changed = true;
                }

                if (force || targetArea.AxisY.IsStartedFromZero != sourceArea.AxisY.IsStartedFromZero)
                {
                    targetArea.AxisY.IsStartedFromZero = sourceArea.AxisY.IsStartedFromZero;
                    changed = true;
                }

                if (SynchronizeXAxisStripLines(sourceArea.AxisX, targetArea.AxisX))
                {
                    changed = true;
                }
            }

            int legendCount = Math.Min(sourceChart.Legends.Count, enlargedChart.Legends.Count);
            for (int i = 0; i < legendCount; i++)
            {
                Legend sourceLegend = sourceChart.Legends[i];
                Legend targetLegend = enlargedChart.Legends[i];
                if (force || targetLegend.BackColor != sourceLegend.BackColor)
                {
                    targetLegend.BackColor = sourceLegend.BackColor;
                    changed = true;
                }

                if (force || targetLegend.BackSecondaryColor != sourceLegend.BackSecondaryColor)
                {
                    targetLegend.BackSecondaryColor = sourceLegend.BackSecondaryColor;
                    changed = true;
                }

                if (force || targetLegend.BorderColor != sourceLegend.BorderColor)
                {
                    targetLegend.BorderColor = sourceLegend.BorderColor;
                    changed = true;
                }

                if (force || targetLegend.ShadowColor != sourceLegend.ShadowColor)
                {
                    targetLegend.ShadowColor = sourceLegend.ShadowColor;
                    changed = true;
                }
            }

            return changed;
        }

        private bool SynchronizePoints()
        {
            bool changed = false;
            enlargedChart.SuspendLayout();
            try
            {
                int seriesCount = Math.Min(sourceChart.Series.Count, enlargedChart.Series.Count);
                for (int seriesIndex = 0; seriesIndex < seriesCount; seriesIndex++)
                {
                    Series sourceSeries = sourceChart.Series[seriesIndex];
                    Series targetSeries = enlargedChart.Series[seriesIndex];
                    if (targetSeries.Points.Count > sourceSeries.Points.Count)
                    {
                        targetSeries.Points.Clear();
                        changed = true;
                    }

                    int sourceCount = sourceSeries.Points.Count;
                    int targetCount = targetSeries.Points.Count;
                    if (targetCount >= sourceCount)
                    {
                        continue;
                    }

                    for (int pointIndex = targetCount; pointIndex < sourceCount; pointIndex++)
                    {
                        targetSeries.Points.Add((DataPoint)sourceSeries.Points[pointIndex].Clone());
                    }

                    changed = true;
                }
            }
            finally
            {
                enlargedChart.ResumeLayout(false);
            }

            return changed;
        }

        private static bool SynchronizeXAxisStripLines(Axis sourceAxis, Axis targetAxis)
        {
            if (sourceAxis == null || targetAxis == null)
            {
                return false;
            }

            bool identical = sourceAxis.StripLines.Count == targetAxis.StripLines.Count;
            if (identical)
            {
                for (int i = 0; i < sourceAxis.StripLines.Count; i++)
                {
                    StripLine source = sourceAxis.StripLines[i];
                    StripLine target = targetAxis.StripLines[i];
                    if (DoubleDiffers(source.Interval, target.Interval) || DoubleDiffers(source.IntervalOffset, target.IntervalOffset) || DoubleDiffers(source.StripWidth, target.StripWidth) || source.BorderColor != target.BorderColor || source.BorderWidth != target.BorderWidth || source.BorderDashStyle != target.BorderDashStyle || source.BackColor != target.BackColor)
                    {
                        identical = false;
                        break;
                    }
                }
            }

            if (identical)
            {
                return false;
            }

            targetAxis.StripLines.Clear();
            foreach (StripLine source in sourceAxis.StripLines)
            {
                targetAxis.StripLines.Add(new StripLine { Interval = source.Interval, IntervalOffset = source.IntervalOffset, StripWidth = source.StripWidth, BorderColor = source.BorderColor, BorderWidth = source.BorderWidth, BorderDashStyle = source.BorderDashStyle, BackColor = source.BackColor });
            }

            return true;
        }

        private static bool DoubleDiffers(double a, double b)
        {
            if (double.IsNaN(a) && double.IsNaN(b))
            {
                return false;
            }

            if (double.IsInfinity(a) || double.IsInfinity(b))
            {
                return a != b;
            }

            return Math.Abs(a - b) > 1e-12;
        }
    }
}
