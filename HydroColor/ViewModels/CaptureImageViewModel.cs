using CommunityToolkit.Maui.Extensions;
using CommunityToolkit.Maui.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HydroColor.Models;
using HydroColor.Resources.Strings;
using HydroColor.Services;
using HydroColor.Views;
using System.Numerics;
using static Microsoft.Maui.ApplicationModel.Permissions;
#if ANDROID
using CameraController = HydroColor.Platforms.Android.CameraController;
#elif IOS
using CameraController = HydroColor.Platforms.iOS.CameraController;
#endif

namespace HydroColor.ViewModels
{

    public enum SensorControl
    {
        START,
        STOP
    }

    [QueryProperty(nameof(ImageType), "ImageType")]
    [QueryProperty(nameof(CurrentLocation), "CurrentLocation")]
    public partial class CaptureImageViewModel : ObservableObject
    {
        [ObservableProperty]
        bool showNumericTiltAndHeading = false; // display values for tilt, heading, and sun angles (shown in camera diagnostics mode)

        // The text beside the waiting indicator: "hold steady" while images are being taken, then "processing"
        [ObservableProperty]
        string captureStatusText = Strings.CaptureImage_HoldSteady;

        [ObservableProperty]
        HydroColorImageType imageType;

        [ObservableProperty]
        Location currentLocation;

        [ObservableProperty]
        double trueNorthHeading = double.NaN;

        [ObservableProperty]
        double deviceOffNadirAngle = double.NaN;

        [ObservableProperty]
        double inclinometerYPosition;

        [ObservableProperty]
        double compassDisplayRotation;

        [ObservableProperty]
        double sunElevationAngle;

        [ObservableProperty]
        double sunAzimuth;

        [ObservableProperty]
        double targetAzimuthArrowRotation;

        [ObservableProperty]
        bool waitingForImageResults;

        [ObservableProperty]
        bool compassVisible = true;

        [ObservableProperty]
        string imageCollectionHelpText = "";

        [ObservableProperty]
        Color captureButtonColor = Colors.White;

        [ObservableProperty]
        bool cameraPreviewLayoutFinished;

        [ObservableProperty]
        CameraController camControl = new CameraController();

        double magneticDeclination;

        HydroColorImageCaptureModel CapturedImageData;

        // used to correct a 180 flip in the compass above certain device tilt
        double compassHeadingCorrection = 0;

        // last raw compass reading (magnetic north), NaN until the first reading
        double compassMagneticHeading = double.NaN;

        // Rough direction of the back camera from the orientation sensor, degrees clockwise from north.
        // Only used to decide whether the iOS compass reading is flipped by 180 degrees. NaN when unknown.
        double orientationCameraHeading = double.NaN;

        // Rough direction of the top edge of the phone from the orientation sensor (same frame as orientationCameraHeading)
        double orientationTopEdgeHeading = double.NaN;

        // true while the iOS compass is following the top edge of the phone instead of the camera (tilt above 90 only)
        bool compassFlipped;

#if IOS
        // Orientation in the magnetic-north frame, which works without location services (typed coordinates)
        readonly HydroColor.Platforms.iOS.MagneticNorthOrientation iosOrientation = new();
#endif

        // true while this page is on screen (between ViewAppearing and ViewUnloaded)
        bool _pageActive;

        // true once the result of a capture (success or failure) has been acted on.
        // The camera can report more than once, for example for the raw and the processed photo on iOS.
        bool _captureResultHandled;

        // true while OpenCameraPreview is running, so two triggers cannot open the camera twice
        bool _openingCamera;

        // The window whose Resumed event is subscribed. Kept here because Shell.Current can already be gone
        // when the page unloads while Android is destroying the activity.
        Window _resumedWindow;

        public CaptureImageViewModel()
        {
            camControl.ImageCaptureCompletedEvent += ImageCaptureCompleted;
#if ANDROID
            camControl.PreviewFailedEvent += PreviewFailed;
#endif
        }

#if ANDROID
        // how many times the camera has been reopened on this page after the preview failed to start
        int _previewRetries;

        // The camera could not start its preview and has been closed. Open it again, a limited number of times.
        void PreviewFailed(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (_previewRetries >= 3)
                {
                    return;
                }
                _previewRetries++;

                // give the page layout time to settle, since a resize during camera setup is what makes it fail
                await Task.Delay(150);

                if (_pageActive && CameraPreviewLayoutFinished)
                {
                    await OpenCameraPreview();
                }
            });
        }
#endif

        // need to wait for the layout to finish before opening the camera
        async partial void OnCameraPreviewLayoutFinishedChanged(bool value)
        {
            if (!value)
            {
                // The preview surface was destroyed: the app went to the background or the page is closing.
                CamControl.CloseCamera();
                return;
            }

            await OpenCameraPreview();
        }

        // Called when the app returns to the foreground.
        // The camera can be taken away while the app is not in front (screen locked, another camera app opened)
        // without the preview surface being recreated, so it is reopened here if needed.
        async void Window_Resumed(object sender, EventArgs e)
        {
            if (_pageActive && CameraPreviewLayoutFinished)
            {
                await OpenCameraPreview();
            }
        }

        // Opens the camera and starts the preview, unless it is already open
        async Task OpenCameraPreview()
        {
            if (_captureResultHandled)
            {
                return; // a capture has already finished and the page is closing
            }

            if (WaitingForImageResults)
            {
                // The app went to the background during a capture and the camera was closed before the image arrived.
                _captureResultHandled = true;
                CaptureFailed("The app was moved to the background during the capture.");
                return;
            }

            if (CamControl.IsOpen || _openingCamera)
            {
                return;
            }
            _openingCamera = true;

            try
            {
                // Check camera permission
                PermissionStatus permissionStatus = await HardwarePermissions.RequestPermission<Camera>();
                if (permissionStatus != PermissionStatus.Granted)
                {
                    await Shell.Current.GoToAsync($"..", true);
                    return;
                }

                try
                {
                    CamControl.OpenCamera();
                }
                catch (NotSupportedException)
                {
                    await Shell.Current.CurrentPage.DisplayAlertAsync(Strings.CameraController_NoCameraTitle, Strings.CameraController_NoCameraMessage, Strings.CameraController_NoCameraDismissButton);
                    await Shell.Current.GoToAsync($"..", true);
                }
                catch (InvalidOperationException)
                {
                    await Shell.Current.CurrentPage.DisplayAlertAsync("Camera Session", "A camera session could not be opened.", "OK");
                    await Shell.Current.GoToAsync($"..", true);
                }
                catch (Exception ex)
                {
                    await Shell.Current.CurrentPage.DisplayAlertAsync("Camera Error", ex.Message, "OK");
                    await Shell.Current.GoToAsync($"..", true);
                }
            }
            finally
            {
                _openingCamera = false;
            }

        }

        [RelayCommand]
        void ViewAppearing()
        {
            _pageActive = true;

            // In camera diagnostics mode, show the tilt, heading and sun angles as numbers
            ShowNumericTiltAndHeading = CameraDiagnostics.Enabled;

            // Reopen the camera if needed when the app returns to the foreground
            if (_resumedWindow != null)
            {
                _resumedWindow.Resumed -= Window_Resumed;
            }
            _resumedWindow = Shell.Current?.Window;
            if (_resumedWindow != null)
            {
                _resumedWindow.Resumed += Window_Resumed;
            }

            if (CurrentLocation.Latitude == 0 || CurrentLocation.Longitude == 0)
            {
                ImageCollectionHelpText = Strings.CaptureImage_NoGPSNoHeadingHelp;
                CompassVisible = false;
                CurrentLocation.Accuracy = 0;
            }
            else
            {

                magneticDeclination = MagneticDeclination.GetDeclination(CurrentLocation.Latitude, CurrentLocation.Longitude);
                SunAngles sunAngles = SunModel.GetSunPosition(DateTime.UtcNow, CurrentLocation.Latitude, CurrentLocation.Longitude);
                SunElevationAngle = sunAngles.ElevationAngle;
                SunAzimuth = sunAngles.Azimuth;

                TargetAzimuthArrowRotation = -ImageType.TargetAzimuthAngleFromSun - SunAzimuth;

                ToggleCompass(SensorControl.START);
            }

            ToggleOrientation(SensorControl.START);
        }

        [RelayCommand]
        void ViewUnloaded()
        {
            _pageActive = false;
            if (_resumedWindow != null)
            {
                _resumedWindow.Resumed -= Window_Resumed;
                _resumedWindow = null;
            }

            ToggleCompass(SensorControl.STOP);
            ToggleOrientation(SensorControl.STOP);
            CamControl.CloseCamera();
        }

        [RelayCommand]
        void CompassHelp()
        {
            var CompassHelpPopup = new CompassCalibrationHelpPopup();
            CompassHelpPopup.BindingContext = this;

            Shell.Current.CurrentPage.ShowPopupAsync(CompassHelpPopup);
        }

        [RelayCommand]
        void AdditionalCompassHelp()
        {
            try
            {
                Uri uri = new Uri("https://www.youtube.com/watch?v=-Uq7AmSAjt8");
                Browser.Default.OpenAsync(uri, BrowserLaunchMode.SystemPreferred);
            }
            catch
            {

            }

        }

        [RelayCommand]
        async Task CaptureButton()
        {
            if (WaitingForImageResults)
            {
                return; // a capture is already under way
            }

            CaptureStatusText = Strings.CaptureImage_HoldSteady;
            WaitingForImageResults = true;
            CapturedImageData = new();

            CapturedImageData.ImageCapturedAtCorrectAngles = VerifyImageAngles();
            CapturedImageData.ImageLocation = CurrentLocation;
            CapturedImageData.MagneticDeclination = magneticDeclination;
            CapturedImageData.SunElevationAngle = SunElevationAngle;
            CapturedImageData.SunAzimuthAngle = SunAzimuth;
            CapturedImageData.ImageAzimuthAngle = TrueNorthHeading;
            CapturedImageData.ImageOffNadirAngle = DeviceOffNadirAngle;

            ToggleCompass(SensorControl.STOP);
            ToggleOrientation(SensorControl.STOP);
            try
            {
                _secondImageState = 0;
                _secondImageUsed = false;
                _firstPercentOfRange = null;
                _secondPercentOfRange = null;
                CamControl.KeepRunningAfterCapture = true;   // the camera must stay open for the second image
                CamControl.TakeRAWImage();
                // Wait for ImageCaptureCompleted callback
            }
            catch (NotSupportedException ex)
            {
                await Shell.Current.CurrentPage.DisplayAlertAsync("Camera Not Supported", ex.Message, "OK");
                await Shell.Current.GoToAsync($"..", true);
            }
            catch(Exception ex)
            {
                await Shell.Current.CurrentPage.DisplayAlertAsync("Camera Error", ex.Message, "OK");
                await Shell.Current.GoToAsync($"..", true);
            }
            
        }


        // Two-step capture. The first image uses the camera's own exposure and is a complete measurement.
        // A second image is then taken at the same ISO with a longer exposure time, aimed to put the brightest
        // color at TargetSignalFraction of the sensor's range, and replaces the first image's values only if it
        // passes its checks. Anything that goes wrong with the second image leaves the first in use.
        const double TargetSignalFraction = 0.60;
        const double AcceptedSignalFraction = 0.75;      // a second image at or above this is not used
        const double LargestExposureFactor = 16;
        const double SmallestUsefulFactor = 1.05;        // the second image is always taken unless it would be no brighter than the first
        const double LongestSecondExposureSeconds = 0.5;
        const int SecondImageTimeoutMs = 5000;

        // 0 = no second image requested, 1 = waiting for it, 2 = settled (arrived, failed or timed out)
        int _secondImageState;
        bool _secondImageUsed;
        double _firstSignalFraction;
        double _exposureFactor = 1;
        ColorChannelData<double> _firstLightLevel;

        // Each image's red, green and blue medians as a percent of the sensor's range (shown in diagnostics);
        // null when not known
        double[] _firstPercentOfRange;
        double[] _secondPercentOfRange;

        // The three colors' medians as a percent of the sensor's range, or null without a white level
        static double[] PercentOfRange(ColorChannelData<double> median, ColorChannelData<double> black, double? whiteLevel)
        {
            if (whiteLevel == null)
            {
                return null;
            }
            double w = whiteLevel.Value;
            return new[]
            {
                Math.Round(100 * (median.Red - black.Red) / (w - black.Red), 1),
                Math.Round(100 * (median.Green - black.Green) / (w - black.Green), 1),
                Math.Round(100 * (median.Blue - black.Blue) / (w - black.Blue), 1)
            };
        }

        async void ImageCaptureCompleted(object sender, ImageCaptureEventArgs e)
        {
            // The second, brighter image of this capture, or its failure. Only one of arrival and time limit settles it.
            if (Volatile.Read(ref _secondImageState) == 1)
            {
                if (Interlocked.CompareExchange(ref _secondImageState, 2, 1) == 1)
                {
                    // The last image has been taken; the phone no longer needs to stay on the target
                    MainThread.BeginInvokeOnMainThread(() => CaptureStatusText = Strings.CaptureImage_ImageProcessingInProgress);
                    await SecondImageArrived(e);
                }
                return;
            }

            if (_captureResultHandled)
            {
                return;
            }
            _captureResultHandled = true;

            try
            {
                // No image data means the camera reported that the capture failed
                if (e.ImageData == null)
                {
                    CaptureFailed(e.ErrorMessage);
                    return;
                }

                // Set if the image is too bright to measure
                string tooBright = null;

                // The first image's signal level and camera ISO, for choosing the second image's exposure
                double? firstFraction = null;
                double firstCameraISO = 0;

                await Task.Factory.StartNew(() =>
                {
                    CapturedImageData.LocalTimeStamp = DateTime.Now;
                    CapturedImageData.UTCOffset = DateTimeOffset.Now.Offset.TotalHours;

                    // Reduce the raw image to the median value of each color as soon as possible, to reduce memory usage
                    CapturedImageData.MedianPixelValue = BayerPatternDemosaic.GetMedianPixelValues(e.ImageData);
                    tooBright = BayerPatternDemosaic.CheckForSaturation(CapturedImageData.MedianPixelValue, e.ImageData.BlackLevel, e.ImageData.WhiteLevel);
                    firstFraction = BayerPatternDemosaic.HighestSignalFraction(CapturedImageData.MedianPixelValue, e.ImageData.BlackLevel, e.ImageData.WhiteLevel);
                    firstCameraISO = e.ImageData.CameraISO;
                    _firstPercentOfRange = PercentOfRange(CapturedImageData.MedianPixelValue, e.ImageData.BlackLevel, e.ImageData.WhiteLevel);

                    CapturedImageData.BlackLevel = e.ImageData.BlackLevel;
                    CapturedImageData.SensorSensitivity = e.ImageData.SensorSensitivity;
                    CapturedImageData.ExposureTime = e.ImageData.ExposureTime;
                    CapturedImageData.JpegImage = e.ImageData.JpegImage;
                    CapturedImageData.BayerFilterPattern = e.ImageData.BayerFilterPattern;
                    CapturedImageData.CameraId = e.ImageData.CameraId;
                    CapturedImageData.RawImageWidth = e.ImageData.ImageWidth;
                    CapturedImageData.RawImageHeight = e.ImageData.ImageHeight;

                    // Camera diagnostics (null unless diagnostics mode is on). The processing lines are added
                    // when the capture is finished, for whichever image is used.
                    CapturedImageData.Diagnostics = e.ImageData.Diagnostics;

                    // clearing out the very large ImageData instance (Should go out of scope and be garbage collected regardless).
                    e.ImageData = null;

                });

                if (tooBright != null)
                {
                    // In diagnostics mode the exposure values are added, since a rejected image has no results page to show them
                    try
                    {
                        if (CapturedImageData.Diagnostics != null)
                        {
                            AddProcessingDiagnostics(CapturedImageData);
                            tooBright += "\n\n" + string.Join("\n", CapturedImageData.Diagnostics.Items
                                .Where(i => i.Key.StartsWith("USED") || i.Key.StartsWith("Percent of range") || i.Key.StartsWith("Preview"))
                                .Select(i => $"{i.Key}: {i.Value}"));
                        }
                    }
                    catch
                    {
                    }

                    CaptureFailed(tooBright);
                    return;
                }

                _firstSignalFraction = firstFraction ?? 0;
                try
                {
                    _firstLightLevel = OpticalPropertiesCalculator.ComputeRelativeLightLevel(CapturedImageData);
                }
                catch
                {
                    _firstLightLevel = new();   // only shown in diagnostics
                }

                if (!PlanSecondImage(firstFraction, CapturedImageData.ExposureTime, firstCameraISO, out double secondSeconds, out string note))
                {
                    FinishCapture(note);
                    return;
                }

                Volatile.Write(ref _secondImageState, 1);

                MainThread.BeginInvokeOnMainThread(() =>
                {
                    try
                    {
                        if (!_pageActive || !CamControl.IsOpen)
                        {
                            throw new InvalidOperationException("the camera was closed");
                        }
                        CamControl.KeepRunningAfterCapture = false;   // the preview stops after this image, as before
                        CamControl.TakeRAWImage(firstCameraISO, secondSeconds);
                    }
                    catch (Exception ex)
                    {
                        if (Interlocked.CompareExchange(ref _secondImageState, 2, 1) == 1)
                        {
                            FinishCapture("not taken: " + ex.Message);
                        }
                    }
                });

                _ = Task.Delay(SecondImageTimeoutMs).ContinueWith(t =>
                {
                    if (Interlocked.CompareExchange(ref _secondImageState, 2, 1) == 1)
                    {
                        FinishCapture("not used: the camera did not return it in time");
                    }
                });
            }
            catch (Exception ex)
            {
                // Any error while processing the image is reported to the user instead of closing the app
                CaptureFailed(ex.Message);
            }

        }

        // Decides whether a second, brighter image is worth taking, and its exposure time
        bool PlanSecondImage(double? firstFraction, double firstSeconds, double cameraISO, out double seconds, out string note)
        {
            seconds = 0;
            note = null;
            _exposureFactor = 1;

            if (firstFraction == null)
            {
                note = "not taken: the phone reports no white level";
                return false;
            }

            ManualExposureLimits limits;
            try
            {
                limits = CamControl.GetManualExposureLimits();
            }
            catch
            {
                note = "not taken: the exposure limits could not be read";
                return false;
            }
            if (!limits.Supported || cameraISO <= 0 || firstSeconds <= 0)
            {
                note = "not taken: this phone cannot set the exposure";
                return false;
            }

            double wanted = firstFraction.Value > 0 ? TargetSignalFraction / firstFraction.Value : LargestExposureFactor;
            wanted = Math.Clamp(wanted, 1, LargestExposureFactor);

            // Not longer than the camera allows, and not longer than LongestSecondExposureSeconds
            // (unless the first image was already longer than that)
            double longest = Math.Min(limits.MaxExposureSeconds, Math.Max(firstSeconds, LongestSecondExposureSeconds));
            seconds = Math.Min(firstSeconds * wanted, longest);
            _exposureFactor = seconds / firstSeconds;

            if (_exposureFactor < SmallestUsefulFactor)
            {
                note = "not taken: the first image is bright enough";
                return false;
            }
            return true;
        }

        // The second image has arrived or failed. Its values replace the first image's only if it came from the
        // same camera, is brighter than the first, and is below AcceptedSignalFraction.
        async Task SecondImageArrived(ImageCaptureEventArgs e)
        {
            string note;
            try
            {
                if (e.ImageData == null)
                {
                    note = "not used: " + (e.ErrorMessage ?? "the capture failed");
                }
                else
                {
                    note = await Task.Run(() =>
                    {
                        HydroColorRawImageData raw = e.ImageData;
                        try
                        {
                            if (raw.CameraId != CapturedImageData.CameraId || raw.BayerFilterPattern != CapturedImageData.BayerFilterPattern ||
                                raw.ImageWidth != CapturedImageData.RawImageWidth || raw.ImageHeight != CapturedImageData.RawImageHeight)
                            {
                                return "not used: it came from a different camera";
                            }

                            ColorChannelData<double> median = BayerPatternDemosaic.GetMedianPixelValues(raw);
                            _secondPercentOfRange = PercentOfRange(median, raw.BlackLevel, raw.WhiteLevel);
                            double? fraction = BayerPatternDemosaic.HighestSignalFraction(median, raw.BlackLevel, raw.WhiteLevel);
                            if (fraction == null || fraction.Value >= AcceptedSignalFraction)
                            {
                                return "not used: too bright" + (fraction == null ? "" : string.Format(System.Globalization.CultureInfo.InvariantCulture, " ({0:F0}% of the range)", 100 * fraction.Value));
                            }
                            if (fraction.Value <= _firstSignalFraction)
                            {
                                return "not used: not brighter than the first image";
                            }

                            // The thumbnail, time, location and angles stay those of the first image
                            CapturedImageData.MedianPixelValue = median;
                            CapturedImageData.BlackLevel = raw.BlackLevel;
                            CapturedImageData.SensorSensitivity = raw.SensorSensitivity;
                            CapturedImageData.ExposureTime = raw.ExposureTime;
                            if (raw.Diagnostics != null)
                            {
                                CapturedImageData.Diagnostics = raw.Diagnostics;
                            }
                            _secondImageUsed = true;
                            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "used, at {0:F0}% of the range", 100 * fraction.Value);
                        }
                        finally
                        {
                            raw.RawImagePixelData = null;   // release the large raw image
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                note = "not used: " + ex.Message;
            }

            FinishCapture(note);
        }

        // Ends the capture: returns to the previous page with the image data. In diagnostics mode the processing
        // lines for the image that is used, and the outcome of the second image, are added first.
        void FinishCapture(string secondImageNote)
        {
            try
            {
                if (CapturedImageData.Diagnostics != null)
                {
                    AddProcessingDiagnostics(CapturedImageData);

                    CaptureDiagnostics twoStep = new();
                    twoStep.Add("Second image", () => secondImageNote);
                    twoStep.Add("Exposure factor", () => Math.Round(_exposureFactor, 2));
                    twoStep.Add("First image percent of range (R G B)", () => _firstPercentOfRange);
                    if (_secondPercentOfRange != null)
                    {
                        // shown whether or not the second image was used
                        twoStep.Add("Second image percent of range (R G B)", () => _secondPercentOfRange);
                    }
                    twoStep.Add("First image light level (R G B)", () => new[] { _firstLightLevel.Red, _firstLightLevel.Green, _firstLightLevel.Blue });
                    if (_secondImageUsed)
                    {
                        twoStep.Add("Second / first light level (R G B)", () =>
                        {
                            ColorChannelData<double> second = OpticalPropertiesCalculator.ComputeRelativeLightLevel(CapturedImageData);
                            return new[]
                            {
                                Math.Round(second.Red / _firstLightLevel.Red, 4),
                                Math.Round(second.Green / _firstLightLevel.Green, 4),
                                Math.Round(second.Blue / _firstLightLevel.Blue, 4)
                            };
                        });
                    }
                    CapturedImageData.Diagnostics.Items.InsertRange(0, twoStep.Items);
                }
            }
            catch
            {
            }

            // Was getting intermittitent error on Android: 'Only the original thread that created a view hierarchy can touch its views'
            // invoking this on the main thread seems to have solved this issue, but not 100% certain
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (!_pageActive)
                {
                    return; // the user left the page while the image was being processed
                }

                try
                {
                    await Shell.Current.GoToAsync($"..", true, new Dictionary<string, object>
                    {
                        [ImageType.HCImageTag.ToString()] = CapturedImageData
                    });
                }
                catch
                {
                }
            });
        }

        // Adds the values actually used for processing to the top of the diagnostics list.
        // They are taken from the stored image data, not read from the camera again.
        static void AddProcessingDiagnostics(HydroColorImageCaptureModel image)
        {
            try
            {
                CaptureDiagnostics used = new();
                ColorChannelData<double> m = image.MedianPixelValue;
                ColorChannelData<double> b = image.BlackLevel;
                double? whiteLevel = image.Diagnostics.WhiteLevel;

                used.Add("USED exposure time (s)", () => image.ExposureTime);
                used.Add("USED sensitivity", () => image.SensorSensitivity);
                used.Add("USED black level (R G B)", () => new[] { b.Red, b.Green, b.Blue });
                used.Add("USED median count (R G B)", () => new[] { m.Red, m.Green, m.Blue });
                used.Add("Measured square (raw pixels)", () =>
                {
                    int side = 2 * ((int)(Math.Min(image.RawImageWidth, image.RawImageHeight) / 2 * BayerPatternDemosaic.MeasuredSquareFraction) + 1);
                    return $"{side} x {side} centered in {image.RawImageWidth} x {image.RawImageHeight}";
                });

                // The light level of this image, from the same function the measurement uses
                used.Add("Computed light level (R G B)", () =>
                {
                    ColorChannelData<double> level = OpticalPropertiesCalculator.ComputeRelativeLightLevel(image);
                    return new[] { level.Red, level.Green, level.Blue };
                });
                used.Add("Counts above black (R G B)", () => new[] { m.Red - b.Red, m.Green - b.Green, m.Blue - b.Blue });
                used.Add("Percent of range (R G B)", () =>
                {
                    if (whiteLevel == null)
                    {
                        return null;
                    }
                    double w = whiteLevel.Value;
                    return new[]
                    {
                        Math.Round(100 * (m.Red - b.Red) / (w - b.Red), 1),
                        Math.Round(100 * (m.Green - b.Green) / (w - b.Green), 1),
                        Math.Round(100 * (m.Blue - b.Blue) / (w - b.Blue), 1)
                    };
                });

                // Lines the camera code marked USED (on iOS, the camera ISO and baseline exposure that give the
                // sensitivity) are moved up to sit directly under the sensitivity line.
                List<KeyValuePair<string, string>> cameraUsed = image.Diagnostics.Items.Where(i => i.Key.StartsWith("USED")).ToList();
                image.Diagnostics.Items.RemoveAll(i => i.Key.StartsWith("USED"));
                used.Items.InsertRange(2, cameraUsed);

                image.Diagnostics.Items.InsertRange(0, used.Items);
            }
            catch
            {
            }
        }

        // Shows the capture failed message and returns to the previous page
        void CaptureFailed(string detail)
        {
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                WaitingForImageResults = false;

                if (!_pageActive)
                {
                    return; // the user already left the page
                }

                try
                {
                    string message = Strings.CaptureImage_CaptureFailedMessage;
                    if (!string.IsNullOrEmpty(detail))
                    {
                        message += "\n\n" + detail;
                    }

                    await Shell.Current.CurrentPage.DisplayAlertAsync(Strings.CaptureImage_CaptureFailedTitle, message, Strings.CaptureImage_CaptureFailedDismissButton);
                    await Shell.Current.GoToAsync($"..", true);
                }
                catch
                {
                }
            });
        }

        private void ToggleCompass(SensorControl sensorControl)
        {
            if (Compass.Default.IsSupported)
            {
                if (!Compass.Default.IsMonitoring && sensorControl == SensorControl.START)
                {
                    // Turn on compass
#if ANDROID
                    androidHeadingHistory.Clear();
#endif
                    Compass.Default.ReadingChanged += Compass_ReadingChanged;
                    Compass.Default.Start(SensorSpeed.UI, applyLowPassFilter: false); // the filter only applies to Android, where readings are smoothed in AndroidCameraHeading
                }
                else if (Compass.Default.IsMonitoring && sensorControl == SensorControl.STOP)
                {
                    // Turn off compass
                    Compass.Default.Stop();
                    Compass.Default.ReadingChanged -= Compass_ReadingChanged;
                }
            }
            else if (sensorControl == SensorControl.START) // Attempting to start sensor that is not supported
            {
                Shell.Current.CurrentPage.DisplayAlertAsync(Strings.CaptureImage_NoCompassTitle, Strings.CaptureImage_NoCompassMessage, Strings.CaptureImage_NoCompassDismissButton);

            }
            
        }

        private void Compass_ReadingChanged(object sender, CompassChangedEventArgs e)
        {
#if ANDROID
            compassMagneticHeading = AndroidCameraHeading(e.Reading.HeadingMagneticNorth);
#else
            compassMagneticHeading = e.Reading.HeadingMagneticNorth;
#endif
            UpdateHeading();
        }

#if ANDROID
        // Android: the last camera-direction readings, for smoothing (the same 10-reading average MAUI's filter uses)
        readonly Queue<double> androidHeadingHistory = new();

        // The Android compass follows the top edge of the phone: above a tilt of 90 it reads the opposite of the
        // camera direction, and it has no usable direction while the top edge is close to vertical. MAUI's own
        // filter averages across that reversal, which made the compass spin near 90. So each raw reading is
        // turned to the camera direction first and smoothed afterwards.
        double AndroidCameraHeading(double rawCompassHeading)
        {
            double sample = rawCompassHeading;

            if (double.IsNaN(orientationCameraHeading))
            {
                // camera close to straight down or up: the top edge is near level, so the tilt gives the reversal
                if (DeviceOffNadirAngle > 90)
                {
                    sample += 180;
                }
            }
            else if (double.IsNaN(orientationTopEdgeHeading))
            {
                // top edge close to vertical: use the camera direction from the orientation sensor (magnetic north)
                sample = orientationCameraHeading;
            }
            else if (Math.Abs(((rawCompassHeading - orientationCameraHeading + 540) % 360) - 180) > 90)
            {
                sample += 180; // the compass is reading the opposite of the camera direction
            }

            androidHeadingHistory.Enqueue(sample * Math.PI / 180);
            if (androidHeadingHistory.Count > 10)
            {
                androidHeadingHistory.Dequeue();
            }

            double sin = 0;
            double cos = 0;
            foreach (double radians in androidHeadingHistory)
            {
                sin += Math.Sin(radians);
                cos += Math.Cos(radians);
            }
            return (Math.Atan2(sin, cos) * 180 / Math.PI + 360) % 360;
        }
#endif

        // Recomputes the heading from the last compass reading and the current flip correction.
        // Called for every compass and every orientation reading.
        private void UpdateHeading()
        {
            if (double.IsNaN(compassMagneticHeading))
            {
                return;
            }

            CheckForFlippedCompass((float)DeviceOffNadirAngle);

            TrueNorthHeading = (compassMagneticHeading + magneticDeclination + compassHeadingCorrection) % 360;
            // (360 - correction) is the same angle as -correction, but keeps the rotation value continuous across a flip
            CompassDisplayRotation = -compassMagneticHeading - magneticDeclination + (360 - compassHeadingCorrection) % 360;

            VerifyImageAngles();
        }

        private void ToggleOrientation(SensorControl sensorControl)
        {
#if IOS
            if (iosOrientation.IsSupported)
            {
                if (!iosOrientation.IsMonitoring && sensorControl == SensorControl.START)
                {
                    iosOrientation.ReadingChanged += OrientationChanged;
                    iosOrientation.Start();
                }
                else if (iosOrientation.IsMonitoring && sensorControl == SensorControl.STOP)
                {
                    iosOrientation.Stop();
                    iosOrientation.ReadingChanged -= OrientationChanged;
                }
                return;
            }
#endif

            if (OrientationSensor.Default.IsSupported)
            {
                if (!OrientationSensor.Default.IsMonitoring && sensorControl == SensorControl.START)
                {
                    // Turn on compass
                    OrientationSensor.Default.ReadingChanged += Orientation_ReadingChanged;
                    OrientationSensor.Default.Start(SensorSpeed.UI);
                }
                else if (OrientationSensor.Default.IsMonitoring && sensorControl == SensorControl.STOP)
                {
                    // Turn off compass
                    OrientationSensor.Default.Stop();
                    OrientationSensor.Default.ReadingChanged -= Orientation_ReadingChanged;
                }
            }
            else if (sensorControl == SensorControl.START) // Attempting to start sensor that is not supported
            {
                Shell.Current.CurrentPage.DisplayAlertAsync(Strings.CaptureImage_NoOrientationTitle, Strings.CaptureImage_NoOrientationMessage, Strings.CaptureImage_NoOrientationDismissButton);

            }
        }

        private void Orientation_ReadingChanged(object sender, OrientationSensorChangedEventArgs e)
        {
            OrientationChanged(e.Reading.Orientation);
        }

        private void OrientationChanged(Quaternion orientation)
        {
            // Update UI Label with orientation state
            Vector3 a = ToEulerAngles(orientation);
            DeviceOffNadirAngle = a.X;
            UpdateInclinometerDisplay(a.X, ImageType.TargetOffNadirAngle);

            // Direction of the back camera (device -Z) in the earth frame (X east, Y north, Z up)
            Vector3 camera = Vector3.Transform(-Vector3.UnitZ, orientation);
            bool cameraNearVertical = Math.Sqrt(camera.X * camera.X + camera.Y * camera.Y) < 0.25;
            orientationCameraHeading = cameraNearVertical ? double.NaN : Math.Atan2(camera.X, camera.Y) * 180 / Math.PI;

            Vector3 topEdge = Vector3.Transform(Vector3.UnitY, orientation);
            bool topEdgeNearVertical = Math.Sqrt(topEdge.X * topEdge.X + topEdge.Y * topEdge.Y) < 0.25;
            orientationTopEdgeHeading = topEdgeNearVertical ? double.NaN : Math.Atan2(topEdge.X, topEdge.Y) * 180 / Math.PI;

            UpdateHeading();
            VerifyImageAngles();
        }

        private void UpdateInclinometerDisplay(double currentOffNadirAngle, double targetAngle)
        {
            double sensitivity = 4;
            InclinometerYPosition = (currentOffNadirAngle - targetAngle) * sensitivity;
        }

        private void CheckForFlippedCompass(float tiltAngle)
        {
#if ANDROID
            compassHeadingCorrection = 0; // already turned to the camera direction in AndroidCameraHeading
#endif

#if IOS
            // The iOS compass flips by 180 degrees near a tilt of 135, at a different angle on the way up than on
            // the way down. So above 90 the flip is not taken from the tilt: the compass reads either the camera
            // direction or its opposite, and the rough camera direction from the orientation sensor says which.
            if (float.IsNaN(tiltAngle) || tiltAngle <= 90)
            {
                compassFlipped = false;
            }
            else if (!double.IsNaN(orientationCameraHeading) && !double.IsNaN(compassMagneticHeading))
            {
                // both are relative to magnetic north
                double difference = Math.Abs(((compassMagneticHeading - orientationCameraHeading + 540) % 360) - 180);
                if (difference > 120)
                {
                    compassFlipped = true;
                }
                else if (difference < 60)
                {
                    compassFlipped = false;
                }
                // between 60 and 120: keep the last decision
            }

            // no rough direction (camera close to straight up): keep the last decision

            if (!compassFlipped)
            {
                compassHeadingCorrection = 0;
            }
            else if (double.IsNaN(orientationCameraHeading) || double.IsNaN(orientationTopEdgeHeading))
            {
                compassHeadingCorrection = 180;
            }
            else
            {
                // The compass is following the top edge: turn it to the camera direction.
                // Exactly 180 when the phone is level side to side, a few degrees either side when it leans.
                compassHeadingCorrection = (orientationCameraHeading - orientationTopEdgeHeading + 360) % 360;
            }
#endif
        }

        bool VerifyImageAngles()
        {
            double TargetAngle1 = (SunAzimuth + 135) % 360;
            double TargetAngle2 = SunAzimuth - 135;
            TargetAngle2 = TargetAngle2 > 0 ? TargetAngle2 : 360 + TargetAngle2;

            double TargetAngle1_OffsetDeg = ((TrueNorthHeading - TargetAngle1 + 540) % 360) - 180;
            double TargetAngle2_OffsetDeg = ((TrueNorthHeading - TargetAngle2 + 540) % 360) - 180;

            bool GoodHeading = (Math.Abs(TargetAngle1_OffsetDeg) < 8) || (Math.Abs(TargetAngle2_OffsetDeg) < 8);
            bool GoodTilt = Math.Abs(DeviceOffNadirAngle - ImageType.TargetOffNadirAngle) < 3;

            if (GoodTilt && GoodHeading)
            {  
                CaptureButtonColor = Colors.LimeGreen;
                return true;
            }
            else
            {
                CaptureButtonColor = Colors.White;
                return false;
            }
        }

        private Vector3 ToEulerAngles(Quaternion q)
        {
            Vector3 angles = new();

            // roll / x
            double sinr_cosp = 2 * (q.W * q.X + q.Y * q.Z);
            double cosr_cosp = 1 - 2 * (q.X * q.X + q.Y * q.Y);
            angles.X = (float)Math.Atan2(sinr_cosp, cosr_cosp);

            // pitch / y
            double sinp = 2 * (q.W * q.Y - q.Z * q.X);
            if (Math.Abs(sinp) >= 1)
            {
                angles.Y = (float)Math.CopySign(Math.PI / 2, sinp);
            }
            else
            {
                angles.Y = (float)Math.Asin(sinp);
            }

            // yaw / z
            double siny_cosp = 2 * (q.W * q.Z + q.X * q.Y);
            double cosy_cosp = 1 - 2 * (q.Y * q.Y + q.Z * q.Z);
            angles.Z = (float)Math.Atan2(siny_cosp, cosy_cosp);

            angles.X *= (float)(180 / Math.PI);
            angles.Y *= (float)(180 / Math.PI);
            angles.Z *= (float)(180 / Math.PI);

            return angles;
        }
    }

    
}
