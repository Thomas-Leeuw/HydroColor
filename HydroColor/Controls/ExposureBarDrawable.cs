using System.Globalization;

namespace HydroColor.Controls
{
    // A bar along a logarithmic exposure time axis, for the sensitivity test page: colored where the
    // exposure time was tested, gray elsewhere, with a mark at one exposure time. Under the bar, on the
    // same axis, an optional curve shows how far off the exposure time is at each exposure.
    public class ExposureBarDrawable : IDrawable
    {
        public class Segment
        {
            public double From, To;   // milliseconds
            public Color Color = Colors.Gray;
        }

        public double Min = 0.01, Max = 1000;   // milliseconds, both above zero
        public List<Segment> Segments { get; } = new();
        public double? Mark;                    // an exposure time to point at
        public string MarkLabel = "";

        public List<(double Ms, double Percent)> Curve { get; } = new();   // the error at each exposure time; empty for none
        public double Limit = 2;                // percent: the dashed line, and where the curve changes color
        public double CurveTop = 3;             // percent at the top of the curve's axis
        public bool HasCurve => Curve.Count > 1;

        public void Draw(ICanvas canvas, RectF area)
        {
            const float left = 34, right = 12, top = 18, barHeight = 18;
            float width = area.Width - left - right;
            if (width <= 0 || !(Min > 0) || !(Max > Min))
            {
                return;
            }

            float PX(double ms) => left + (float)(Math.Log10(Math.Clamp(ms, Min, Max) / Min) / Math.Log10(Max / Min)) * width;

            // Not tested: the whole bar in gray, then the tested parts over it
            canvas.FillColor = Color.FromArgb("#424242");
            canvas.FillRectangle(left, top, width, barHeight);
            foreach (Segment segment in Segments)
            {
                canvas.FillColor = segment.Color;
                canvas.FillRectangle(PX(segment.From), top, Math.Max(PX(segment.To) - PX(segment.From), 2), barHeight);
            }

            // The curve, when there is one, sits between the bar and the axis labels
            float plotTop = top + barHeight + 8;
            float plotHeight = HasCurve ? area.Height - plotTop - 34 : 0;
            bool drawCurve = HasCurve && plotHeight > 0 && CurveTop > 0;
            float axisY = drawCurve ? plotTop + plotHeight : top + barHeight;   // where the marks and labels hang

            canvas.FontSize = 10;
            canvas.FontColor = Colors.LightGray;
            canvas.StrokeSize = 1;
            canvas.StrokeDashPattern = null;

            // A mark and a label at each power of ten
            for (int power = (int)Math.Ceiling(Math.Log10(Min)); power <= (int)Math.Floor(Math.Log10(Max)); power++)
            {
                double value = Math.Pow(10, power);
                if (drawCurve)
                {
                    canvas.StrokeColor = Color.FromArgb("#333333");
                    canvas.DrawLine(PX(value), plotTop, PX(value), axisY);
                }
                canvas.StrokeColor = Color.FromArgb("#808080");
                canvas.DrawLine(PX(value), axisY, PX(value), axisY + 3);
                canvas.DrawString(value.ToString("G3", CultureInfo.InvariantCulture), PX(value) - 22, axisY + 3, 44, 14,
                    HorizontalAlignment.Center, VerticalAlignment.Center);
            }
            canvas.DrawString("Exposure time (ms)", left, axisY + 17, width, 14, HorizontalAlignment.Center, VerticalAlignment.Center);

            if (drawCurve)
            {
                float PY(double percent) => plotTop + (float)(1 - Math.Clamp(percent, 0, CurveTop) / CurveTop) * plotHeight;

                // Zero, the limit (dashed) and the top of the axis, each with its value at the left
                foreach (double value in new[] { 0, Limit, CurveTop })
                {
                    bool isLimit = value == Limit;
                    canvas.StrokeColor = Color.FromArgb(isLimit ? "#BBBBBB" : "#333333");
                    canvas.StrokeDashPattern = isLimit ? new float[] { 4, 4 } : null;
                    canvas.DrawLine(left, PY(value), left + width, PY(value));
                    canvas.DrawString(value.ToString("0.#", CultureInfo.InvariantCulture) + "%", 0, PY(value) - 7, left - 4, 14,
                        HorizontalAlignment.Right, VerticalAlignment.Center);
                }
                canvas.StrokeDashPattern = null;

                // The curve: red above the limit, green at or below it, as on the bar
                canvas.StrokeSize = 2;
                for (int i = 1; i < Curve.Count; i++)
                {
                    bool over = (Curve[i - 1].Percent + Curve[i].Percent) / 2 > Limit;
                    canvas.StrokeColor = Color.FromArgb(over ? "#EF5350" : "#66BB6A");
                    canvas.DrawLine(PX(Curve[i - 1].Ms), PY(Curve[i - 1].Percent), PX(Curve[i].Ms), PY(Curve[i].Percent));
                }
            }

            if (Mark != null)
            {
                float x = PX(Mark.Value);
                canvas.StrokeColor = Colors.White;
                canvas.StrokeSize = 1.5f;
                canvas.DrawLine(x, top - 4, x, top + barHeight);
                float labelLeft = Math.Clamp(x - 60, 0, Math.Max(0, area.Width - 120));
                canvas.DrawString(MarkLabel, labelLeft, 0, 120, 14, HorizontalAlignment.Center, VerticalAlignment.Center);
            }
        }
    }
}
