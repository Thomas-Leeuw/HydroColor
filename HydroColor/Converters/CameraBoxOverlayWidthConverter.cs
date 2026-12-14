using System.Globalization;

namespace HydroColor.Converters
{
    public class CameraBoxOverlayWidthConverter : IValueConverter
    {

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double width = (double)value;

            // the preview's width is the camera picture's shortest side
            double side = width * HydroColor.Services.BayerPatternDemosaic.DrawnSquareFraction;

            // Optional parameter: the border's thickness, added on both sides so that the opening inside the
            // border is the stated fraction. Used where the square is small and the border would cover much of it.
            if (parameter != null && double.TryParse(parameter.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double border))
            {
                side += 2 * border;
            }

            return side;

        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }

    }
}
