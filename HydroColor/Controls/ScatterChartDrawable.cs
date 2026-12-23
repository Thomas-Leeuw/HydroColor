using System.Globalization;

namespace HydroColor.Controls
{
    // A small chart for the sensitivity test page: dots and lines on a logarithmic or evenly spaced horizontal
    // axis and a vertical axis centered on zero. Drawn on the platform's own canvas, so no chart package is needed.
    public class ScatterChartDrawable : IDrawable
    {
        public class Dot
        {
            public double X, Y;
            public Color Color = Colors.White;
            public bool Ring;   // drawn as an open circle: the reference
        }

        public List<Dot> Dots { get; } = new();
        public List<(double X, double Y)> Line { get; } = new();                 // solid: a fitted line
        public List<List<(double X, double Y)>> DashedLines { get; } = new();    // dashed: the limits
        public bool LogX = true;                // false: an evenly spaced horizontal axis
        public double XMin = 1, XMax = 100;     // both above zero on a logarithmic axis
        public double YRange = 3;               // the vertical axis runs from -YRange to +YRange
        public double? ShadeFrom, ShadeTo;      // a shaded range of X
        public string XTitle = "";

        // The smallest of three vertical ranges that holds every dot and the line. A value beyond the
        // largest is drawn at the edge.
        public void FitYRange()
        {
            double largest = Dots.Select(d => Math.Abs(d.Y)).Concat(Line.Select(p => Math.Abs(p.Y))).DefaultIfEmpty(0).Max();
            YRange = largest <= 3 ? 3 : largest <= 6 ? 6 : 12;
        }

        public void Draw(ICanvas canvas, RectF area)
        {
            const float left = 34, right = 10, top = 6, bottom = 32;
            float width = area.Width - left - right, height = area.Height - top - bottom;
            if (width <= 0 || height <= 0 || !(XMax > XMin) || (LogX && !(XMin > 0)) || !(YRange > 0))
            {
                return;
            }

            float PX(double x)
            {
                double clamped = Math.Clamp(x, XMin, XMax);
                double fraction = LogX ? Math.Log10(clamped / XMin) / Math.Log10(XMax / XMin) : (clamped - XMin) / (XMax - XMin);
                return left + (float)fraction * width;
            }
            float PY(double y) => top + (float)((YRange - Math.Clamp(y, -YRange, YRange)) / (2 * YRange)) * height;

            if (ShadeFrom != null && ShadeTo != null)
            {
                canvas.FillColor = Color.FromArgb("#262626");
                canvas.FillRectangle(PX(ShadeFrom.Value), top, PX(ShadeTo.Value) - PX(ShadeFrom.Value), height);
            }

            canvas.FontSize = 10;
            canvas.FontColor = Colors.LightGray;
            canvas.StrokeSize = 1;
            canvas.StrokeDashPattern = null;

            // Seven horizontal lines, labelled in percent
            for (int k = -3; k <= 3; k++)
            {
                double value = k * YRange / 3;
                canvas.StrokeColor = Color.FromArgb(k == 0 ? "#808080" : "#333333");
                canvas.DrawLine(left, PY(value), left + width, PY(value));
                canvas.DrawString(value.ToString("+0;-0;0", CultureInfo.InvariantCulture), 0, PY(value) - 7, left - 4, 14,
                    HorizontalAlignment.Right, VerticalAlignment.Center);
            }

            // Where the vertical lines go
            List<double> ticks = new();
            if (LogX)
            {
                // 1, 2 and 5 times each power of ten
                for (int power = (int)Math.Floor(Math.Log10(XMin)); power <= (int)Math.Ceiling(Math.Log10(XMax)); power++)
                {
                    foreach (double multiple in new[] { 1.0, 2.0, 5.0 })
                    {
                        double value = multiple * Math.Pow(10, power);
                        if (value >= XMin * 0.999 && value <= XMax * 1.001)
                        {
                            ticks.Add(value);
                        }
                    }
                }
            }
            else
            {
                // About ten evenly spaced lines, at a round step
                double rough = (XMax - XMin) / 10;
                double tenth = Math.Pow(10, Math.Floor(Math.Log10(rough)));
                double step = new[] { 1.0, 2.0, 5.0, 10.0 }.Select(m => m * tenth).First(s => s >= rough * 0.999);
                for (double value = Math.Ceiling(XMin / step) * step; value <= XMax + step * 0.001; value += step)
                {
                    ticks.Add(value);
                }
            }

            foreach (double value in ticks)
            {
                canvas.StrokeColor = Color.FromArgb("#333333");
                canvas.DrawLine(PX(value), top, PX(value), top + height);

                // A short mark under the axis. The label is drawn like those on the left: on iOS a label in a
                // lower, top-aligned box was not drawn at all.
                canvas.StrokeColor = Color.FromArgb("#808080");
                canvas.DrawLine(PX(value), top + height, PX(value), top + height + 3);
                canvas.DrawString(value.ToString("G3", CultureInfo.InvariantCulture), PX(value) - 22, top + height + 3, 44, 14,
                    HorizontalAlignment.Center, VerticalAlignment.Center);
            }
            canvas.DrawString(XTitle, left, top + height + 17, width, 14, HorizontalAlignment.Center, VerticalAlignment.Center);

            void DrawPath(List<(double X, double Y)> points)
            {
                for (int i = 1; i < points.Count; i++)
                {
                    canvas.DrawLine(PX(points[i - 1].X), PY(points[i - 1].Y), PX(points[i].X), PY(points[i].Y));
                }
            }

            canvas.StrokeColor = Color.FromArgb("#BBBBBB");
            canvas.StrokeDashPattern = new float[] { 4, 4 };
            foreach (List<(double X, double Y)> dashed in DashedLines)
            {
                DrawPath(dashed);
            }

            canvas.StrokeDashPattern = null;
            canvas.StrokeColor = Colors.White;
            canvas.StrokeSize = 1.5f;
            DrawPath(Line);

            foreach (Dot dot in Dots)
            {
                if (dot.Ring)
                {
                    canvas.StrokeColor = dot.Color;
                    canvas.StrokeSize = 1.5f;
                    canvas.DrawCircle(PX(dot.X), PY(dot.Y), 5);
                }
                else
                {
                    canvas.FillColor = dot.Color;
                    canvas.FillCircle(PX(dot.X), PY(dot.Y), 3.5f);
                }
            }
        }
    }
}
