
namespace HydroColor.Models
{
    public enum BayerFilterType
    {
        BGGR,
        GBRG,
        GRBG,
        RGGB,
        Unknown = -99
    }

    public class ColorChannelData<T>
    {
        public T Red { get; set; } 
        public T Green { get; set; } 
        public T Blue { get; set; } 
    }

    public class HydroColorRawImageData
    {
        // Identifies the physical camera (lens and sensor) that produced the raw image
        public string CameraId { get; set; }
        public byte[] RawImagePixelData { get; set; }
        public int ImageHeight { get; set; }
        public int ImageWidth { get; set; }
        public int RowStride { get; set; }
        public double ExposureTime { get; set; }
        public double SensorSensitivity { get; set; }

        // The camera's own ISO setting for this image, which a manual exposure needs to repeat it.
        // (On iOS the sensitivity used in the calculation is a different number.)
        public double CameraISO { get; set; }
        public BayerFilterType BayerFilterPattern { get; set; }
        public ColorChannelData<double> BlackLevel { get; set; } = new();

        // The raw value of a fully saturated pixel; null if the phone does not report it
        public double? WhiteLevel { get; set; }
        public byte[] JpegImage { get; set; }

        // Camera diagnostics for this image; null unless diagnostics mode is on
        public HydroColor.Services.CaptureDiagnostics Diagnostics { get; set; }
    }

}
