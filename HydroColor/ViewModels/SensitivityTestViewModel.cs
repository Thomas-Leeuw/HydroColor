using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HydroColor.Models;
using HydroColor.Services;
using System.Globalization;
using System.Text;
using static Microsoft.Maui.ApplicationModel.Permissions;
#if ANDROID
using CameraController = HydroColor.Platforms.Android.CameraController;
#elif IOS
using CameraController = HydroColor.Platforms.iOS.CameraController;
#endif

namespace HydroColor.ViewModels
{
    // Sensitivity test (camera diagnostics mode only). Takes a series of raw images of a steady, evenly lit
    // target with the ISO and exposure time set by the app, and reports whether the computed light level
    // stays the same. Each image is processed with the same functions as a measurement.
    public partial class SensitivityTestViewModel : ObservableObject
    {
        const string Instructions = "Fill the square with a steady, evenly lit target (a gray card in daylight or open shade, not under mains-powered lamps). Keep the phone still, then press Start.";

        // The diagnostics lines that describe the camera and sensor (not the settings of one image), printed at the
        // bottom of the results. The names must match those used by the camera code on each platform.
        static readonly HashSet<string> CameraInfoLabels = new()
        {
            // Android
            "Camera opened", "Camera used", "Lenses behind opened camera", "Hardware level", "Bayer pattern", "Raw size",
            "Row length (bytes)", "Pixel array size", "Active area", "Active area, raw", "Raw margin", "Black level, fixed",
            "Optical black regions", "White level, fixed", "ISO range", "Highest analog ISO", "Exposure time range (ns)",
            "Exposure metering regions allowed", "Aperture (f-number)", "Available apertures", "Focal length (mm)",
            "Focus distance calibration", "Lens shading applied to raw",
            // iOS
            "Camera type", "Lenses behind camera", "Camera format", "Lens model", "Default crop size",
            "Black level, reported", "White level", "ISO range of format", "Aperture, camera (f-number)"
        };

        [ObservableProperty]
        bool cameraPreviewLayoutFinished;

        [ObservableProperty]
        CameraController camControl = new CameraController() { KeepRunningAfterCapture = true };

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(StartCommand))]
        [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
        bool isRunning;

        [ObservableProperty]
        string statusText = Instructions;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(CopyCommand))]
        [NotifyCanExecuteChangedFor(nameof(EmailCommand))]
        string resultsText = "";

        bool _pageActive;
        bool _openingCamera;
        CancellationTokenSource _cancel;
        TaskCompletionSource<ImageCaptureEventArgs> _pendingCapture;

        // One captured image of the test
        class TestStep
        {
            public string Label;
            public double RequestedISO = double.NaN;
            public double RequestedSeconds = double.NaN;
            public double UsedSensitivity;
            public double UsedSeconds;
            public ColorChannelData<double> Counts = new();      // above the black level
            public double PercentOfRange = double.NaN;           // brightest color
            public ColorChannelData<double> LightLevel = new();
            public string Extra = "";
            public double BaselineExposure = double.NaN;   // iOS only
            public string CameraId;                        // the physical camera that produced the image
            public string Aperture = "?";                  // f-number as reported, "?" when unknown
            public string Pattern;            // the reported color pattern, e.g. "GBRG" (colors in reading order)
            public double[] PositionCounts;   // counts above black at the four tile positions; only for the pattern check
            public List<KeyValuePair<string, string>> CameraInfo;   // lines that describe the camera; first image only
        }

        public SensitivityTestViewModel()
        {
            CamControl.ImageCaptureCompletedEvent += (sender, e) => _pendingCapture?.TrySetResult(e);
        }

        async partial void OnCameraPreviewLayoutFinishedChanged(bool value)
        {
            if (!value)
            {
                // The preview surface was destroyed: the app went to the background or the page is closing.
                _cancel?.Cancel();
                CamControl.CloseCamera();
                return;
            }

            await OpenCameraPreview();
        }

        // Called when the app returns to the foreground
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
            if (CamControl.IsOpen || _openingCamera)
            {
                return;
            }
            _openingCamera = true;

            try
            {
                PermissionStatus permissionStatus = await HardwarePermissions.RequestPermission<Camera>();
                if (permissionStatus != PermissionStatus.Granted)
                {
                    await Shell.Current.GoToAsync("..", true);
                    return;
                }

                CamControl.OpenCamera();
            }
            catch (Exception ex)
            {
                await Shell.Current.CurrentPage.DisplayAlertAsync("Camera Error", ex.Message, "OK");
                await Shell.Current.GoToAsync("..", true);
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
            Shell.Current.Window.Resumed -= Window_Resumed;
            Shell.Current.Window.Resumed += Window_Resumed;
        }

        [RelayCommand]
        void ViewUnloaded()
        {
            _pageActive = false;
            Shell.Current.Window.Resumed -= Window_Resumed;
            _cancel?.Cancel();
            try
            {
                CamControl.RestoreAutoExposure();
            }
            catch
            {
            }
            CamControl.CloseCamera();
        }

        bool CanStart => !IsRunning;
        bool CanCancel => IsRunning;
        bool CanCopy => !string.IsNullOrEmpty(ResultsText);

        [RelayCommand(CanExecute = nameof(CanCancel))]
        void Cancel()
        {
            _cancel?.Cancel();
        }

        [RelayCommand(CanExecute = nameof(CanCopy))]
        async Task Copy()
        {
            try
            {
                await Clipboard.Default.SetTextAsync(ResultsText);
            }
            catch
            {
            }
        }

        // Sends the results as a text file, with the same email steps as the data file on the Library page
        [RelayCommand(CanExecute = nameof(CanCopy))]
        void Email()
        {
            string model = $"{DeviceInfo.Manufacturer} {DeviceInfo.Model}";
            string resultLine = ResultsText.Split('\n').FirstOrDefault(line => line.StartsWith("=== RESULT:"))?.Trim(' ', '=', '\r') ?? "";
            string fileModel = string.Concat(DeviceInfo.Model.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            string attachmentName = $"HydroColor_SensitivityTest_{fileModel}_{DateTime.Now:yyyyMMdd_HHmmss}.txt";

            // Windows line endings, so the file opens correctly in any editor
            string text = ResultsText.Replace("\r\n", "\n").Replace("\n", "\r\n");

            new FileReaderWriter().EmailTextFile(text, attachmentName,
                $"HydroColor sensitivity test, {model}, {resultLine}",
                "The HydroColor sensitivity test results are attached. Do not reply to this email.");
        }

        [RelayCommand(CanExecute = nameof(CanStart))]
        async Task Start()
        {
            IsRunning = true;
            ResultsText = "";
            _cancel = new CancellationTokenSource();
            CancellationToken ct = _cancel.Token;

            List<TestStep> steps = new();
            string rangeNote = "";
            double? analogISOLimit = null;
            string stopReason = null;   // why the test did not run to the end; goes into the results

            try
            {
                ManualExposureLimits limits = CamControl.GetManualExposureLimits();
                analogISOLimit = limits.MaxAnalogISO;

                // Reference image with automatic exposure, to find how bright the target is.
                // It is taken even on a phone that cannot run the rest of the test, so that the results
                // still hold the color pattern check and the camera's values.
                StatusText = "Measuring the target...";
                CamControl.RestoreAutoExposure();
                await Task.Delay(1500, ct);
                TestStep reference = await CaptureStep("AUTO", null, null, ct);
                steps.Add(reference);

                if (!limits.Supported)
                {
                    stopReason = "This phone does not let the app set the ISO and exposure time, so the test cannot run.";
                    StatusText = stopReason;
                    return;
                }

                // ISO x exposure time that puts the brightest color at about 30% of the sensor range
                double product = reference.UsedSensitivity * reference.UsedSeconds;
                if (reference.PercentOfRange > 0)
                {
                    product *= Math.Clamp(30 / reference.PercentOfRange, 0.1, 10);
                }

                double minSeconds = limits.MinExposureSeconds;
                double maxSeconds = Math.Min(limits.MaxExposureSeconds, 0.25);
                double isoLow = Math.Max(limits.MinISO, product / maxSeconds);
                double isoHigh = Math.Min(limits.MaxISO, product / minSeconds);
                if (!(isoHigh > isoLow))
                {
                    stopReason = "The target is too bright or too dark for this test.";
                    StatusText = stopReason;
                    return;
                }
                if (isoLow > limits.MinISO * 1.01 || isoHigh < limits.MaxISO * 0.99)
                {
                    rangeNote = string.Format(CultureInfo.InvariantCulture,
                        "In this light the sweep covers ISO {0:F0} to {1:F0} of the phone's {2:F0} to {3:F0}.",
                        isoLow, isoHigh, limits.MinISO, limits.MaxISO);
                }

                // ISO sweep: ISO x exposure time is kept constant, so the signal should stay about the same
                List<double> isoValues = new();
                for (int i = 0; i < 10; i++)
                {
                    isoValues.Add(isoLow * Math.Pow(isoHigh / isoLow, i / 9.0));
                }
                if (limits.MaxAnalogISO is double analogLimit && analogLimit > isoLow && analogLimit < isoHigh)
                {
                    isoValues.Add(analogLimit);
                    isoValues.Sort();
                }

                for (int i = 0; i < isoValues.Count; i++)
                {
                    StatusText = $"ISO sweep: image {i + 1} of {isoValues.Count}";
                    steps.Add(await CaptureStep("ISO", isoValues[i], product / isoValues[i], ct));
                }

                // Exposure sweep: ISO is fixed and the exposure time is stepped. The steps are signal levels (percent of
                // range, brightest color), scaled from the level measured in the first ISO step. 1 and 2 show the
                // error at low signal; 85 and 95 are above the levels a measurement uses, and show where the sensor
                // stops being linear.
                double[] targetPercents = { 1, 2, 5, 10, 20, 30, 45, 75, 85, 95 };
                double measuredPercent = steps.First(s => s.Label == "ISO").PercentOfRange;
                if (!(measuredPercent > 0))
                {
                    measuredPercent = 30;   // white level not reported: assume the aim was met
                }

                double fixedISO = Math.Max(isoLow, targetPercents.Max() / measuredPercent * product / maxSeconds);
                if (fixedISO <= isoHigh)
                {
                    for (int i = 0; i < targetPercents.Length; i++)
                    {
                        double seconds = targetPercents[i] / measuredPercent * product / fixedISO;
                        if (seconds < minSeconds || seconds > maxSeconds)
                        {
                            continue;
                        }
                        StatusText = $"Exposure sweep: image {i + 1} of {targetPercents.Length}";
                        steps.Add(await CaptureStep("EXP", fixedISO, seconds, ct));
                    }
                }

                // Second exposure sweep at a high ISO, where the same signal levels need much shorter exposure times.
                // It is judged as the "Short exposure" check. With the first sweep it also shows whether an error at
                // short times is in the exposure time (the same time at both ISO) or in the black level (the same
                // counts at both ISO).
                double highISO = Math.Min(isoHigh, limits.MaxAnalogISO ?? fixedISO * 8);
                if (fixedISO <= isoHigh && highISO >= fixedISO * 1.5)
                {
                    double[] shortPercents = { 5, 10, 20, 30, 45, 65 };
                    for (int i = 0; i < shortPercents.Length; i++)
                    {
                        double seconds = shortPercents[i] / measuredPercent * product / highISO;
                        if (seconds < minSeconds || seconds > maxSeconds)
                        {
                            continue;
                        }
                        StatusText = $"Short exposure sweep: image {i + 1} of {shortPercents.Length}";
                        steps.Add(await CaptureStep("EXP2", highISO, seconds, ct));
                    }
                }

                // The first ISO step again, to see whether the light changed during the test
                StatusText = "Repeating the first image...";
                steps.Add(await CaptureStep("REPEAT", isoValues[0], product / isoValues[0], ct));

                StatusText = "Test complete. " + Instructions;
            }
            catch (OperationCanceledException)
            {
                stopReason = "The test was cancelled.";
                StatusText = "Test cancelled.";
            }
            catch (Exception ex)
            {
                stopReason = "The test stopped: " + ex.Message;
                StatusText = "Test stopped: " + ex.Message;
            }
            finally
            {
                try
                {
                    CamControl.RestoreAutoExposure();
                }
                catch
                {
                }

                // Results are written even when no image was taken, so that a phone that cannot run the test
                // still gives a report with the reason
                ResultsText = BuildResults(steps, rangeNote, analogISOLimit, stopReason);
                System.Diagnostics.Debug.WriteLine("HydroColor sensitivity test\n" + ResultsText);
                IsRunning = false;
            }
        }

        // Takes one image (automatic exposure when iso is null) and reduces it to the values for the table.
        // Stops the test if the camera does not answer within 10 seconds.
        async Task<TestStep> CaptureStep(string label, double? iso, double? seconds, CancellationToken ct)
        {
            await Task.Delay(150, ct);

            TaskCompletionSource<ImageCaptureEventArgs> capture = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingCapture = capture;

            if (iso == null)
            {
                CamControl.TakeRAWImage();
            }
            else
            {
                CamControl.TakeRAWImage(iso.Value, seconds.Value);
            }

            Task finished = await Task.WhenAny(capture.Task, Task.Delay(TimeSpan.FromSeconds(10), ct));
            ct.ThrowIfCancellationRequested();
            if (finished != capture.Task)
            {
                throw new TimeoutException("the camera did not return an image.");
            }

            ImageCaptureEventArgs e = await capture.Task;
            if (e.ImageData == null)
            {
                throw new InvalidOperationException(e.ErrorMessage ?? "the capture failed.");
            }

            return await Task.Run(() =>
            {
                HydroColorRawImageData raw = e.ImageData;

                // The same processing as a measurement image
                HydroColorImageCaptureModel image = new()
                {
                    MeasuredPixelValue = BayerPatternDemosaic.GetMeasuredPixelValues(raw),
                    BlackLevel = raw.BlackLevel,
                    ExposureTime = raw.ExposureTime,
                    SensorSensitivity = raw.SensorSensitivity
                };
                ColorChannelData<double> lightLevel = OpticalPropertiesCalculator.ComputeRelativeLightLevel(image);

                TestStep step = new()
                {
                    Label = label,
                    RequestedISO = iso ?? double.NaN,
                    RequestedSeconds = seconds ?? double.NaN,
                    UsedSensitivity = raw.SensorSensitivity,
                    UsedSeconds = raw.ExposureTime,
                    CameraId = raw.CameraId,
                    Counts = new()
                    {
                        Red = image.MeasuredPixelValue.Red - image.BlackLevel.Red,
                        Green = image.MeasuredPixelValue.Green - image.BlackLevel.Green,
                        Blue = image.MeasuredPixelValue.Blue - image.BlackLevel.Blue
                    },
                    LightLevel = lightLevel
                };

                CaptureDiagnostics d = raw.Diagnostics;

                // The brightest color as a percent of the sensor's range, from the same function and the same white level
                // that a measurement uses to accept or reject an image
                double? fraction = BayerPatternDemosaic.HighestSignalFraction(image.MeasuredPixelValue, raw.BlackLevel, raw.WhiteLevel);
                if (fraction != null)
                {
                    step.PercentOfRange = 100 * fraction.Value;
                }

                string Find(string name) => d?.Items.FirstOrDefault(i => i.Key == name).Value ?? "?";
#if IOS
                step.Extra = $"camera ISO {Find("USED camera ISO")}, camera exposure {Find("Exposure time, camera (s)")} s";
                if (double.TryParse(Find("USED baseline exposure"), NumberStyles.Float, CultureInfo.InvariantCulture, out double baselineExposure))
                {
                    step.BaselineExposure = baselineExposure;
                }
                step.Aperture = Find("Aperture, camera (f-number)");
#elif ANDROID
                step.Extra = $"post-raw boost {Find("Post-raw boost")}, black level this capture {Find("Black level, this capture")}";
                step.Aperture = Find("Aperture (f-number)");
#endif

                // Color pattern check, on the automatic-exposure image
                if (iso == null && raw.BayerFilterPattern != BayerFilterType.Unknown)
                {
                    string pattern = raw.BayerFilterPattern.ToString();   // the name lists the colors in reading order
                    double[] measured = BayerPatternDemosaic.GetPositionValues(raw);
                    step.Pattern = pattern;
                    step.PositionCounts = measured.Select((value, i) => value -
                        (pattern[i] == 'R' ? raw.BlackLevel.Red : pattern[i] == 'B' ? raw.BlackLevel.Blue : raw.BlackLevel.Green)).ToArray();
                    step.CameraInfo = d?.Items.Where(i => CameraInfoLabels.Contains(i.Key)).ToList();
                }

                raw.RawImagePixelData = null; // release the large raw image
                return step;
            });
        }

        // Breaks a sentence into lines short enough to read on the phone without sideways scrolling
        static IEnumerable<string> Wrap(string sentence, int width = 56)
        {
            StringBuilder line = new();
            foreach (string word in sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length > 0 && line.Length + 1 + word.Length > width)
                {
                    yield return line.ToString();
                    line.Clear();
                }
                if (line.Length > 0)
                {
                    line.Append(' ');
                }
                line.Append(word);
            }
            if (line.Length > 0)
            {
                yield return line.ToString();
            }
        }

        // Straight-line fit of signal (mean of the three colors, counts above black) against the reported exposure
        // time, over the steps of one sweep at the signal levels a measurement uses. Returns the time at which the
        // line reaches zero signal, and the same offset in counts; null when there are too few steps.
        static (int Images, double ZeroSeconds, double ZeroCounts)? FitExposureOffset(IEnumerable<TestStep> sweep)
        {
            List<(double t, double c)> points = sweep.Where(s => s.PercentOfRange >= 4 && s.PercentOfRange <= 70)
                .Select(s => (t: s.UsedSeconds, c: (s.Counts.Red + s.Counts.Green + s.Counts.Blue) / 3)).ToList();
            if (points.Count < 3)
            {
                return null;
            }
            double meanT = points.Average(p => p.t), meanC = points.Average(p => p.c);
            double spread = points.Sum(p => (p.t - meanT) * (p.t - meanT));
            double slope = spread > 0 ? points.Sum(p => (p.t - meanT) * (p.c - meanC)) / spread : 0;
            if (!(slope > 0))
            {
                return null;
            }
            double intercept = meanC - slope * meanT;
            return (points.Count, -intercept / slope, -intercept);
        }

        // Builds the results text: the overall result and its checks first, then the details.
        // Everything above the table of all images is kept narrow enough to read on the phone.
        static string BuildResults(List<TestStep> steps, string rangeNote, double? analogISOLimit, string stopReason)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            const double limitPercent = 2;

            // No image was taken: only the phone and the reason can be reported
            if (steps.Count == 0)
            {
                return CaptureDiagnostics.DeviceHeader() + "\n\n=== RESULT: NOT RUN ===\n"
                    + string.Join("\n", Wrap(stopReason ?? "No image was taken.")) + "\n";
            }

            // Deviations are relative to the first step of the ISO sweep (or the automatic image if there is none)
            TestStep reference = steps.FirstOrDefault(s => s.Label == "ISO") ?? steps[0];

            // Deviation of each color from the same color in another step, in percent (red, green, blue)
            double[] Deviations(TestStep s, TestStep from) => new[]
            {
                100 * (s.LightLevel.Red / from.LightLevel.Red - 1),
                100 * (s.LightLevel.Green / from.LightLevel.Green - 1),
                100 * (s.LightLevel.Blue / from.LightLevel.Blue - 1)
            };

            // The exposure time offset: how much shorter (+) or longer (-) the real exposure is than the reported
            // one. It is used only when the two exposure sweeps agree better in time than in counts; otherwise the
            // offset is a black level effect, or was not measured, and nothing is corrected.
            var longFit = FitExposureOffset(steps.Where(s => s.Label == "EXP"));
            var shortFit = FitExposureOffset(steps.Where(s => s.Label == "EXP2"));
            double offsetSeconds = 0;
            if (longFit is (_, double longSeconds, double longCounts) && shortFit is (_, double shortSeconds, double shortCounts)
                && longSeconds * shortSeconds > 0
                && Math.Abs(Math.Log(shortSeconds / longSeconds)) < Math.Abs(Math.Log(shortCounts / longCounts)))
            {
                offsetSeconds = shortSeconds;   // the short sweep measures it best
            }

            // Deviation between two steps with the exposure time offset taken out, so that only the ISO is judged
            double TimeFactor(TestStep s) => offsetSeconds != 0 && s.UsedSeconds > offsetSeconds
                ? s.UsedSeconds / (s.UsedSeconds - offsetSeconds) : 1;
            double[] IsoDeviations(TestStep s, TestStep from) => Deviations(s, from)
                .Select(d => 100 * ((1 + d / 100) * TimeFactor(s) / TimeFactor(from) - 1)).ToArray();

            // The largest deviation of each color over a set of steps; null when there are none
            double[] LargestPerColor(IEnumerable<TestStep> rows, TestStep from, Func<TestStep, TestStep, double[]> deviations = null)
            {
                deviations ??= Deviations;
                List<double[]> all = rows.Select(s => deviations(s, from)).ToList();
                return all.Count == 0 ? null
                    : Enumerable.Range(0, 3).Select(color => all.Select(d => d[color]).OrderByDescending(x => Math.Abs(x)).First()).ToArray();
            }

            // Only rows at the signal levels a measurement uses are judged
            bool Counted(TestStep s) => s.PercentOfRange >= 4 && s.PercentOfRange <= 90;
            string RangeText(IEnumerable<double> values, string format) => values.Any()
                ? string.Format(inv, "{0:" + format + "} to {1:" + format + "}", values.Min(), values.Max()) : "";
            // A value the image does not have is shown as a dash
            string Number(double value, string format) => double.IsNaN(value) ? "-" : value.ToString(format, inv);

            // ---------- The checks ----------

            const string checkRow = "{0,-32} {1,6} {2,6} {3,6}  {4}";
            List<string> checks = new();
            bool anyFail = false, anyMissing = false;

            // One row of the result table: the largest deviation of each color. A check that is not judged is marked "info".
            void AddCheck(string what, double[] deviations, bool judged = true)
            {
                if (deviations == null)
                {
                    anyMissing |= judged;
                    checks.Add(string.Format(inv, checkRow, what, "", "", "", "not tested"));
                    return;
                }
                bool pass = deviations.All(d => Math.Abs(d) <= limitPercent);
                anyFail |= judged && !pass;
                checks.Add(string.Format(inv, checkRow, what, Number(deviations[0], "+0.0;-0.0"), Number(deviations[1], "+0.0;-0.0"),
                    Number(deviations[2], "+0.0;-0.0"), judged ? (pass ? "PASS" : "FAIL") : "info"));
            }

            // ISO sweep. Steps above the hardware ISO limit are shown for information only: on a phone that reports
            // the limit, automatic exposure is not expected to go above it.
            List<TestStep> isoRows = steps.Where(s => s.Label == "ISO" && s != reference && Counted(s)).ToList();
            List<TestStep> isoAbove = isoRows.Where(s => analogISOLimit is double analogLimit && s.RequestedISO > analogLimit * 1.001).ToList();
            List<TestStep> isoCounted = isoRows.Except(isoAbove).ToList();
            bool sweepStarted = steps.Any(s => s.Label == "ISO");
            AddCheck(sweepStarted ? "ISO " + RangeText(isoCounted.Append(reference).Select(s => s.RequestedISO), "F0") : "ISO",
                LargestPerColor(isoCounted, reference, IsoDeviations));
            if (isoAbove.Count > 0)
            {
                AddCheck("ISO " + RangeText(isoAbove.Select(s => s.RequestedISO), "F0") + ", above limit", LargestPerColor(isoAbove, reference, IsoDeviations), judged: false);
            }

            // Exposure sweep, against its own step nearest 30% of range
            List<TestStep> exposureSteps = steps.Where(s => s.Label == "EXP" && s.PercentOfRange > 0).ToList();
            TestStep exposureMiddle = exposureSteps.Where(Counted).OrderBy(s => Math.Abs(s.PercentOfRange - 30)).FirstOrDefault();
            string exposureRange = RangeText(exposureSteps.Where(Counted).Select(s => s.UsedSeconds * 1000), "0.##");
            AddCheck("Exposure time" + (exposureRange == "" ? "" : " " + exposureRange + " ms"),
                LargestPerColor(exposureSteps.Where(s => Counted(s) && s != exposureMiddle), exposureMiddle));

            // Short exposure sweep (high ISO), against the same step as the exposure sweep. Absent when it did not run.
            List<TestStep> shortSteps = steps.Where(s => s.Label == "EXP2" && Counted(s)).ToList();
            if (shortSteps.Count > 0 && exposureMiddle != null)
            {
                AddCheck("Short exposure " + RangeText(shortSteps.Select(s => s.UsedSeconds * 1000), "0.##") + " ms",
                    LargestPerColor(shortSteps, exposureMiddle));
            }

            // The automatic-exposure image against the first manual one
            TestStep automatic = steps.FirstOrDefault(s => s.Label == "AUTO");
            AddCheck("Automatic against manual",
                automatic != null && automatic != reference && Counted(automatic) ? Deviations(automatic, reference) : null);

            // The first step again at the end: a difference means the light changed, which makes the run not valid
            TestStep repeat = steps.FirstOrDefault(s => s.Label == "REPEAT");
            bool lightChanged = false;
            if (repeat != null)
            {
                double[] d = Deviations(repeat, reference);
                lightChanged = !d.All(x => Math.Abs(x) <= limitPercent);
                checks.Add(string.Format(inv, checkRow, "Light steady", Number(d[0], "+0.0;-0.0"), Number(d[1], "+0.0;-0.0"),
                    Number(d[2], "+0.0;-0.0"), lightChanged ? "CHANGED" : "PASS"));
            }

            // Every image must come from the same camera at the same aperture
            List<string> cameras = steps.Select(s => s.CameraId).Distinct().ToList();
            List<string> apertures = steps.Select(s => s.Aperture)
                .Where(a => a != "?" && a != CaptureDiagnostics.NotReported).Distinct().ToList();
            bool sameCamera = cameras.Count == 1;
            bool sameAperture = apertures.Count <= 1;
            anyFail |= !(sameCamera && sameAperture);
            checks.Add(string.Format(inv, checkRow, "Same camera and aperture", "", "", "", sameCamera && sameAperture ? "PASS" : "FAIL"));

            // Color pattern: the two green positions must agree on any target
            TestStep patternStep = steps.FirstOrDefault(s => s.PositionCounts != null);
            double[] greens = null;
            double greenDifference = double.NaN;
            bool greensJudged = false;
            if (patternStep != null)
            {
                greens = patternStep.PositionCounts.Where((value, i) => patternStep.Pattern[i] == 'G').ToArray();
                greenDifference = 100 * Math.Abs(greens[0] - greens[1]) / ((greens[0] + greens[1]) / 2);
                greensJudged = !(patternStep.PercentOfRange < 4);
            }
            if (greensJudged)
            {
                anyFail |= greenDifference > limitPercent;
                checks.Add(string.Format(inv, checkRow, "Two greens differ", "", greenDifference.ToString("F1", inv), "",
                    greenDifference <= limitPercent ? "PASS" : "FAIL"));
            }
            else
            {
                anyMissing = true;
                checks.Add(string.Format(inv, checkRow, "Two greens differ", "", "", "", "not tested"));
            }

            (string result, string explanation) = !sweepStarted ? ("NOT RUN", stopReason ?? "The test stopped early.")
                : repeat == null ? ("NOT COMPLETE", stopReason ?? "The test stopped early.")
                : lightChanged ? ("NOT VALID", "The light changed during the test. Run it again.")
                : anyFail ? ("FAIL", "")
                : anyMissing ? ("INCOMPLETE", "Some checks could not be made.")
                : ("PASS", "");

            // iOS: where the baseline exposure starts to rise, which is where the sensor's own gain stops. Information only.
            string baselineNote = null;
            List<TestStep> baselineSteps = steps.Where(s => s.Label == "ISO" && !double.IsNaN(s.BaselineExposure))
                .OrderBy(s => s.RequestedISO).ToList();
            if (baselineSteps.Count > 1)
            {
                TestStep lowest = baselineSteps[0];
                TestStep highest = baselineSteps[^1];
                // The first step whose baseline exposure is clearly above the step before it (0 when there is none)
                int rise = Enumerable.Range(1, baselineSteps.Count - 1)
                    .FirstOrDefault(i => baselineSteps[i].BaselineExposure - baselineSteps[i - 1].BaselineExposure > 0.05);

                baselineNote = rise == 0
                    ? string.Format(inv, "Baseline exposure does not rise up to ISO {0:F0}: its effect on sensitivity was not tested, repeat in dimmer light.", highest.RequestedISO)
                    : Math.Abs(lowest.UsedSensitivity / highest.UsedSensitivity - 1) < 0.01
                        ? string.Format(inv, "Baseline exposure already raised at ISO {0:F0}, the lowest tested; sensitivity used: {1:F1}.", lowest.RequestedISO, highest.UsedSensitivity)
                        : string.Format(inv, "Baseline exposure rises between ISO {0:F0} and {1:F0}; sensitivity used above: {2:F1}.",
                            baselineSteps[rise - 1].RequestedISO, baselineSteps[rise].RequestedISO, highest.UsedSensitivity);
            }

            // ---------- The text ----------

            StringBuilder text = new();
            void Section(string title)
            {
                text.AppendLine();
                text.AppendLine($"--- {title} ---");
            }
            void Paragraph(string sentence)
            {
                foreach (string line in Wrap(sentence))
                {
                    text.AppendLine(line);
                }
            }

            text.AppendLine(CaptureDiagnostics.DeviceHeader());
            text.AppendLine();
            text.AppendLine($"=== RESULT: {result} ===");
            if (explanation != "")
            {
                Paragraph(explanation);
            }
            text.AppendLine();
            text.AppendLine(string.Format(inv, checkRow, "Check (largest deviation, %)", "Red", "Green", "Blue", "Result"));
            foreach (string check in checks)
            {
                text.AppendLine(check);
            }
            text.AppendLine();
            Paragraph(string.Format(inv, "Limit {0:F0}%.{1}", limitPercent, isoAbove.Count > 0 ? " \"info\" rows do not affect the result." : ""));
            Paragraph("Valid only for the ISO and exposure times listed. Repeat in brighter or dimmer light for others.");

            Section("NOTES");
            // The highest ISO the sensor reaches with its own (analog) gain, when the phone reports it
            Paragraph(analogISOLimit is double limit
                ? string.Format(inv, "Hardware ISO limit: {0:F0}. Above it the phone adds gain by other means.", limit)
                : "Hardware ISO limit: not reported by this phone.");
            if (rangeNote != "")
            {
                Paragraph(rangeNote);
            }
            if (offsetSeconds != 0)
            {
                Paragraph(string.Format(inv, "Exposure is about {0:F0} microseconds {1} than the phone reports: more than {2:F0}% error below about {3:0.#} ms. The ISO lines are corrected for it.",
                    Math.Abs(offsetSeconds) * 1e6, offsetSeconds > 0 ? "shorter" : "longer", limitPercent,
                    Math.Abs(offsetSeconds) * 1000 / (limitPercent / 100)));
            }
            if (baselineNote != null)
            {
                Paragraph(baselineNote);
            }
            if (!sameCamera)
            {
                Paragraph("The camera changed during the test: " + string.Join(", ", cameras) + ".");
            }
            if (!sameAperture)
            {
                Paragraph("The aperture changed during the test: " + string.Join(", ", apertures) + ".");
            }

            // The red / blue ratio is for the user to judge with a red or blue target
            if (patternStep != null)
            {
                string p = patternStep.Pattern;
                double red = patternStep.PositionCounts[p.IndexOf('R')];
                double blue = patternStep.PositionCounts[p.IndexOf('B')];

                Section($"COLOR PATTERN ({p}, {patternStep.Label} image)");
                text.AppendLine("Counts above black:");
                text.AppendLine(string.Format(inv, "{0,-9} {1:F1} and {2:F1}, {3}", "Green", greens[0], greens[1],
                    greensJudged ? string.Format(inv, "differ {0:F1}%", greenDifference) : "signal too low to compare"));
                text.AppendLine(string.Format(inv, "{0,-9} {1:F1}", "Red", red));
                text.AppendLine(string.Format(inv, "{0,-9} {1:F1}", "Blue", blue));
                text.AppendLine(string.Format(inv, "{0,-9} {1:F2}  (red target: above 1, blue: below 1)", "Red/blue", red / blue));
                if (greensJudged && greenDifference > limitPercent)
                {
                    text.AppendLine("The colors are not where the phone reports.");
                }
            }

            // The exposure-sweep steps below and above the levels a measurement uses. The counts are shown because
            // at low signal a steady offset of a count or two points to the black level.
            List<TestStep> edgeSteps = exposureSteps.Where(s => s.PercentOfRange < 4 || s.PercentOfRange >= 70).ToList();
            if (exposureMiddle != null && edgeSteps.Count > 0)
            {
                const string edgeRow = "{0,6} {1,6} {2,6} {3,6}  {4,6} {5,6} {6,6}";
                Section("LOW AND HIGH SIGNAL (information only)");
                text.AppendLine(string.Format(inv, "Exposure sweep against its {0:F0}% step:", exposureMiddle.PercentOfRange));
                text.AppendLine(string.Format(inv, edgeRow, "%range", "Red", "Green", "Blue", "Dev R", "Dev G", "Dev B"));
                foreach (TestStep s in edgeSteps)
                {
                    double[] d = Deviations(s, exposureMiddle);
                    text.AppendLine(string.Format(inv, edgeRow, Number(s.PercentOfRange, "F1"),
                        Number(s.Counts.Red, "F0"), Number(s.Counts.Green, "F0"), Number(s.Counts.Blue, "F0"),
                        Number(d[0], "+0.0;-0.0"), Number(d[1], "+0.0;-0.0"), Number(d[2], "+0.0;-0.0")));
                }
            }

            Section("ALL IMAGES");
            text.AppendLine("Set = asked for, Used = reported by the camera.");
            text.AppendLine("Red, Green, Blue = counts above black. Level = light level.");
            text.AppendLine("Dev = percent from the first ISO step.");
            text.AppendLine();

            // The baseline exposure column is shown only when the phone reports one (iOS)
            bool showBaseline = steps.Any(s => !double.IsNaN(s.BaselineExposure));

            text.AppendLine(string.Format(inv, "{0,-6} {1,8} {2,8} ", "Step", "Set ISO", "Set ms")
                + (showBaseline ? string.Format(inv, "{0,8} ", "Base exp") : "")
                + string.Format(inv, "{0,10} {1,8} {2,6} {3,6} {4,6} {5,7} {6,12} {7,12} {8,12} {9,6} {10,6} {11,6}  {12}",
                    "Used sens", "Used ms", "Red", "Green", "Blue", "%range",
                    "Level R", "Level G", "Level B", "Dev R", "Dev G", "Dev B", "Notes"));
            foreach (TestStep s in steps)
            {
                string flag = s.PercentOfRange < 1 ? "LOW SIGNAL. " : s.PercentOfRange > 90 ? "NEAR SATURATION. " : "";
                if (analogISOLimit is double hardwareLimit && s.RequestedISO > hardwareLimit * 1.001)
                {
                    flag = "ABOVE HARDWARE ISO LIMIT. " + flag;
                }
                if (s.CameraId != steps[0].CameraId)
                {
                    flag = $"CAMERA {s.CameraId}. " + flag;
                }
                if (s.Aperture != steps[0].Aperture)
                {
                    flag = $"APERTURE {s.Aperture}. " + flag;
                }
                double[] deviations = Deviations(s, reference);
                text.AppendLine(string.Format(inv, "{0,-6} {1,8} {2,8} ", s.Label, Number(s.RequestedISO, "F0"), Number(s.RequestedSeconds * 1000, "F3"))
                    + (showBaseline ? string.Format(inv, "{0,8} ", Number(s.BaselineExposure, "F2")) : "")
                    + string.Format(inv, "{0,10:F1} {1,8:F3} {2,6:F0} {3,6:F0} {4,6:F0} {5,7} {6,12:G5} {7,12:G5} {8,12:G5} {9,6:+0.0;-0.0} {10,6:+0.0;-0.0} {11,6:+0.0;-0.0}  {12}{13}",
                        s.UsedSensitivity, s.UsedSeconds * 1000, s.Counts.Red, s.Counts.Green, s.Counts.Blue, Number(s.PercentOfRange, "F1"),
                        s.LightLevel.Red, s.LightLevel.Green, s.LightLevel.Blue,
                        deviations[0], deviations[1], deviations[2], flag, s.Extra));
            }

            // What the phone reports about the camera and sensor
            TestStep cameraStep = steps.FirstOrDefault(s => s.CameraInfo != null && s.CameraInfo.Count > 0);
            if (cameraStep != null)
            {
                Section("CAMERA");
                foreach (KeyValuePair<string, string> item in cameraStep.CameraInfo)
                {
                    text.AppendLine($"{item.Key}: {item.Value}");
                }
            }

            return text.ToString();
        }
    }
}
