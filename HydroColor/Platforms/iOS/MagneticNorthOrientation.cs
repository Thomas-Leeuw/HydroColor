using CoreMotion;
using Foundation;
using System.Numerics;

namespace HydroColor.Platforms.iOS
{
    // Device orientation from Core Motion in the magnetic-north frame, which works without location services.
    // Gives the same quaternion convention as the MAUI OrientationSensor (X east, Y north, Z up).
    public class MagneticNorthOrientation
    {
        readonly CMMotionManager motionManager = new CMMotionManager();

        public event Action<Quaternion> ReadingChanged;

        public bool IsSupported => motionManager.DeviceMotionAvailable &&
            CMMotionManager.AvailableAttitudeReferenceFrames.HasFlag(CMAttitudeReferenceFrame.XMagneticNorthZVertical);

        public bool IsMonitoring => motionManager.DeviceMotionActive;

        public void Start()
        {
            motionManager.DeviceMotionUpdateInterval = 0.06; // same as MAUI's SensorSpeed.UI
            motionManager.StartDeviceMotionUpdates(CMAttitudeReferenceFrame.XMagneticNorthZVertical, NSOperationQueue.MainQueue, DataUpdated);
        }

        public void Stop() => motionManager.StopDeviceMotionUpdates();

        void DataUpdated(CMDeviceMotion data, NSError error)
        {
            if (data == null)
            {
                return;
            }

            // Same conversion as the MAUI iOS orientation sensor: rotate 90 degrees about Z so that Y points north
            var field = data.Attitude.Quaternion;
            Quaternion q = new Quaternion((float)field.x, (float)field.y, (float)field.z, (float)field.w);
            Quaternion qz90 = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)(Math.PI / 2.0));
            ReadingChanged?.Invoke(Quaternion.Multiply(qz90, q));
        }
    }
}
