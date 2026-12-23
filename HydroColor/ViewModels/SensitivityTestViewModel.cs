using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HydroColor.Controls;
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
    //
    // The test checks what a measurement relies on. A measurement always uses the camera's lowest ISO, so the
    // images are taken there: a reference at the level a measurement aims at, and a sweep of signal levels made
    // by stepping the exposure time. A second, shorter set at a higher ISO repeats some of the signal levels at
    // shorter exposure times; comparing the two sets measures an error in the exposure time, which is judged
    // on its own and taken out of the signal sweep.
    public partial class SensitivityTestViewModel : ObservableObject
    {
        const string Instructions = "Fill the square with a steady, evenly lit target (a gray card in daylight or open shade, not under mains-powered lamps). Keep the phone still, then press Start.";

        const double ReferencePercent = 60;        // the level a measurement aims at (brightest color, percent of range)
        const double LongestSeconds = 0.5;         // the longest exposure, as in a measurement
        const double HigherIsoFactor = 4;          // the ISO of the short exposures, as a multiple of the lowest ISO
        const double JudgedFloorPercent = 10;      // a color is judged where its own level is between these
        const double JudgedCeilingPercent = 90;
        // The lowest judged step is aimed a little above the floor, so that it does not land just under it
        static readonly double[] SweepPercents = { 2, 5, 12, 20, 30, 40, 50, 60, 75, 85 };
        static readonly double[] TimingPercents = { 12, 20, 30, 40, 50, 60, 75 };

        // A timing error smaller than this, at half the reference exposure time, is treated as none: no offset is
        // reported and nothing is taken out of the signal sweep. Below it the fit mostly shows a difference in
        // response between the two ISO values, which in dim light turns into a large number of microseconds.
        // That false error was 0.1 to 0.25% on an iPhone SE and a Pixel 6 (2026-12-22).
        const double SmallestTimingErrorPercent = 0.5;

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

        // The last run, for the banner, the list of checks and the charts; null before the first run
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasResults))]
        SensitivityTestResults results;

        public bool HasResults => Results != null;

        bool _pageActive;
        bool _openingCamera;
        Window _resumedWindow;   // the window whose return to the foreground is followed
        CancellationTokenSource _cancel;
        TaskCompletionSource<ImageCaptureEventArgs> _pendingCapture;

        // One captured image of the test
        class TestStep
        {
            public string Label;
            public double RequestedISO = double.NaN;
            public double RequestedSeconds = double.NaN;
            public double AimedPercent = double.NaN;             // the signal level aimed at; pairs the two sets of images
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
            public double BandStrength;       // how much more the rows vary than the columns, percent (flicker)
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

            // Reopen the camera if needed when the app returns to the foreground. The window is remembered,
            // because it is already gone when the page is unloaded as the app closes.
            if (_resumedWindow != null)
            {
                _resumedWindow.Resumed -= Window_Resumed;
            }
            _resumedWindow = Shell.Current?.Window;
            if (_resumedWindow != null)
            {
                _resumedWindow.Resumed += Window_Resumed;
            }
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
            Results = null;
            _cancel = new CancellationTokenSource();
            CancellationToken ct = _cancel.Token;

            List<TestStep> steps = new();
            // Steps left out because their exposure time is outside the range
            List<(string Set, double Percent, bool TooLong)> notTaken = new();
            string rangeNote = "";
            string stopReason = null;   // why the test did not run to the end; goes into the results
            double shortestSeconds = double.NaN, longestSeconds = double.NaN;   // the exposure times the test may use

            try
            {
                ManualExposureLimits limits = CamControl.GetManualExposureLimits();

                // Meter image with automatic exposure, to find how bright the target is, as a measurement does.
                // It is taken even on a phone that cannot run the rest of the test, so that the results
                // still hold the color pattern check and the camera's values.
                StatusText = "Measuring the target...";
                CamControl.RestoreAutoExposure();
                await Task.Delay(1500, ct);
                TestStep meter = await CaptureStep("AUTO", null, null, ct);
                steps.Add(meter);

                if (!limits.Supported || limits.MinISO <= 0)
                {
                    stopReason = "This phone does not let the app set the ISO and exposure time, so the test cannot run.";
                    StatusText = stopReason;
                    return;
                }
                if (!(meter.PercentOfRange > 0) || !(meter.UsedSensitivity > 0) || !(meter.UsedSeconds > 0))
                {
                    stopReason = "The target could not be measured (it is too dark, or the phone reports no white level).";
                    StatusText = stopReason;
                    return;
                }

                // As in a measurement: the camera's lowest ISO, and the exposure time that puts the brightest
                // color at the reference level
                double iso = limits.MinISO;
                double minSeconds = limits.MinExposureSeconds;
                double maxSeconds = Math.Min(limits.MaxExposureSeconds, LongestSeconds);
                shortestSeconds = minSeconds;
                longestSeconds = maxSeconds;
                double wantedSeconds = meter.UsedSeconds * (meter.UsedSensitivity / iso) * (ReferencePercent / meter.PercentOfRange);
                if (wantedSeconds < minSeconds)
                {
                    stopReason = "The target is too bright for this test.";
                    StatusText = stopReason;
                    return;
                }
                double referenceSeconds = Math.Min(wantedSeconds, maxSeconds);
                double expectedPercent = ReferencePercent * referenceSeconds / wantedSeconds;
                if (expectedPercent < 20)
                {
                    stopReason = "The target is too dark for this test.";
                    StatusText = stopReason;
                    return;
                }
                if (expectedPercent < ReferencePercent - 5)
                {
                    rangeNote = string.Format(CultureInfo.InvariantCulture,
                        "In this light the reference image reaches only about {0:F0}% of range at the longest exposure ({1:0.##} s).",
                        expectedPercent, referenceSeconds);
                }

                // Reference image: the level a measurement aims at
                StatusText = "Reference image...";
                TestStep referenceStep = await CaptureStep("REF", iso, referenceSeconds, ct);
                referenceStep.AimedPercent = ReferencePercent;
                steps.Add(referenceStep);

                // Signal sweep at the lowest ISO: the exposure time is stepped to give each signal level
                for (int i = 0; i < SweepPercents.Length; i++)
                {
                    double seconds = referenceSeconds * SweepPercents[i] / ReferencePercent;
                    if (SweepPercents[i] == ReferencePercent)
                    {
                        continue;
                    }
                    if (seconds < minSeconds || seconds > maxSeconds)
                    {
                        notTaken.Add(("pixel value", SweepPercents[i], seconds > maxSeconds));
                        continue;
                    }
                    StatusText = $"Pixel value sweep: image {i + 1} of {SweepPercents.Length}";
                    TestStep step = await CaptureStep("SWEEP", iso, seconds, ct);
                    step.AimedPercent = SweepPercents[i];
                    steps.Add(step);
                }

                // The same signal levels at a higher ISO, where they need shorter exposure times.
                // Comparing the two sets shows an error in the exposure time (see FitExposureOffset).
                double higherISO = Math.Min(iso * HigherIsoFactor, limits.MaxAnalogISO ?? limits.MaxISO);
                if (higherISO >= iso * 1.5)
                {
                    for (int i = 0; i < TimingPercents.Length; i++)
                    {
                        double seconds = referenceSeconds * TimingPercents[i] / ReferencePercent * iso / higherISO;
                        if (seconds < minSeconds || seconds > maxSeconds)
                        {
                            notTaken.Add(("short exposure", TimingPercents[i], seconds > maxSeconds));
                            continue;
                        }
                        StatusText = $"Short exposures: image {i + 1} of {TimingPercents.Length}";
                        TestStep step = await CaptureStep("SHORT", higherISO, seconds, ct);
                        step.AimedPercent = TimingPercents[i];
                        steps.Add(step);
                    }
                }
                else
                {
                    rangeNote = (rangeNote + " The short exposures were not taken: the camera's highest ISO is too close to its lowest.").Trim();
                }

                // The reference image again, to see whether the light changed during the test
                StatusText = "Repeating the reference image...";
                steps.Add(await CaptureStep("REPEAT", iso, referenceSeconds, ct));

                StatusText = "Test complete.";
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

                // One sentence for each set of steps left out, for the notes
                foreach (var group in notTaken.GroupBy(n => (n.Set, n.TooLong)))
                {
                    List<string> levels = group.Select(n => n.Percent.ToString("F0", CultureInfo.InvariantCulture) + "%").ToList();
                    bool one = levels.Count == 1;
                    string list = one ? levels[0] : string.Join(", ", levels.Take(levels.Count - 1)) + " and " + levels[^1];
                    rangeNote = (rangeNote + " " + string.Format("The {0} {1} {2} not taken: {3} a {4} exposure than can be used.",
                        list, group.Key.Set, one ? "step was" : "steps were", one ? "it needs" : "they need",
                        group.Key.TooLong ? "longer" : "shorter")).Trim();
                }

                // Results are written even when no image was taken, so that a phone that cannot run the test
                // still gives a report with the reason
                SensitivityTestResults built = BuildResults(steps, rangeNote, stopReason, shortestSeconds, longestSeconds);
                Results = built;
                ResultsText = built.Text;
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

                // Bands across the square, which flickering light leaves in the image
                step.BandStrength = BayerPatternDemosaic.GetBandStrength(raw);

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

        // A step's three light levels (red, green, blue)
        static double[] Levels(TestStep s) => new[] { s.LightLevel.Red, s.LightLevel.Green, s.LightLevel.Blue };

        // Each color's own level as a percent of the sensor's range. PercentOfRange is that of the brightest color.
        static double[] ColorPercents(TestStep s)
        {
            double[] counts = { s.Counts.Red, s.Counts.Green, s.Counts.Blue };
            double brightest = counts.Max();
            return counts.Select(c => brightest > 0 ? s.PercentOfRange * c / brightest : double.NaN).ToArray();
        }

        // The straight-line fit behind the exposure timing check
        class TimingFit
        {
            // One point for each usable pair: the short image's exposure time, 1/tShort - 1/tLong, and the ratio
            public List<(double ShortSeconds, double X, double Ratio)> Points = new();
            public double Intercept = double.NaN;               // c
            public double Slope = double.NaN;                   // -c * d
            public double? Offset;                              // d, in seconds; null when it could not be fitted
            public double LargestMisfitPercent = double.NaN;
        }

        // The exposure time offset in seconds: how much shorter (+) or longer (-) the real exposure is than the
        // reported one. Each pair is the same signal level taken at the lowest ISO (long exposure) and at the
        // higher ISO (short exposure). With an offset d, the ratio of the two light levels is
        //     c * (1 - d * (1/tShort - 1/tLong))
        // where c is the fixed difference between the two ISO values, which includes any error in the ISO the
        // phone reports. A straight-line fit of the ratio against (1/tShort - 1/tLong) gives c and d.
        // The offset is null when there are fewer than three usable pairs.
        // LargestMisfitPercent is how far the worst pair sits off the fitted line. The line has the ISO difference
        // and the time offset taken out, so a pair that is off it has an error of another kind (flickering light
        // is the usual one).
        static TimingFit FitExposureOffset(List<(TestStep Long, TestStep Short)> pairs)
        {
            TimingFit fit = new();
            foreach ((TestStep longStep, TestStep shortStep) in pairs)
            {
                double[] longPercents = ColorPercents(longStep), shortPercents = ColorPercents(shortStep);
                double[] longLevels = Levels(longStep), shortLevels = Levels(shortStep);

                // the colors that are above the judged floor in both images
                List<double> ratios = new();
                for (int c = 0; c < 3; c++)
                {
                    if (longPercents[c] >= JudgedFloorPercent && shortPercents[c] >= JudgedFloorPercent && longLevels[c] > 0)
                    {
                        ratios.Add(shortLevels[c] / longLevels[c]);
                    }
                }
                if (ratios.Count > 0 && longStep.UsedSeconds > 0 && shortStep.UsedSeconds > 0)
                {
                    fit.Points.Add((shortStep.UsedSeconds, 1 / shortStep.UsedSeconds - 1 / longStep.UsedSeconds, ratios.Average()));
                }
            }
            if (fit.Points.Count < 3)
            {
                return fit;
            }

            double meanX = fit.Points.Average(p => p.X), meanY = fit.Points.Average(p => p.Ratio);
            double spread = fit.Points.Sum(p => (p.X - meanX) * (p.X - meanX));
            if (!(spread > 0))
            {
                return fit;
            }
            fit.Slope = fit.Points.Sum(p => (p.X - meanX) * (p.Ratio - meanY)) / spread;
            fit.Intercept = meanY - fit.Slope * meanX;
            fit.LargestMisfitPercent = fit.Points.Max(p => Math.Abs(100 * (p.Ratio / (fit.Intercept + fit.Slope * p.X) - 1)));
            fit.Offset = fit.Intercept > 0 ? -fit.Slope / fit.Intercept : null;
            return fit;
        }

        // The color behind the overall result
        static Color BannerColor(string result) => Color.FromArgb(result == "PASS" ? "#2E7D32" : result == "FAIL" ? "#C62828" : "#8D6E00");

        // Builds the results: the full text (the overall result and its checks first, then the details), and the
        // same result, checks and notes in pieces for the page, with the chart and the exposure time bar.
        // In the text, everything above the table of all images is kept narrow enough to read on the phone.
        // axisMinSeconds and axisMaxSeconds are the exposure times the test may use (not a number when not known).
        static SensitivityTestResults BuildResults(List<TestStep> steps, string rangeNote, string stopReason,
            double axisMinSeconds, double axisMaxSeconds)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            const double limitPercent = 2;         // the checks
            const double steadyLimitPercent = 1;   // the light, between the reference image and its repeat
            const double bandLimitPercent = 0.5;   // bands from flickering light

            string device = CaptureDiagnostics.DeviceHeader();

            // No image was taken: only the phone and the reason can be reported
            if (steps.Count == 0)
            {
                string reason = stopReason ?? "No image was taken.";
                return new SensitivityTestResults
                {
                    Text = device + "\n\n=== RESULT: NOT RUN ===\n" + string.Join("\n", Wrap(reason)) + "\n",
                    Result = "NOT RUN",
                    ResultColor = BannerColor("NOT RUN"),
                    Explanation = reason,
                    DeviceText = device
                };
            }

            // Deviations are relative to the reference image (or the automatic image if the test stopped before it)
            TestStep reference = steps.FirstOrDefault(s => s.Label == "REF") ?? steps[0];
            bool sweepStarted = reference.Label == "REF";

            // Deviation of each color from the same color in another step, in percent (red, green, blue)
            double[] Deviations(TestStep s, TestStep from) => new[]
            {
                100 * (s.LightLevel.Red / from.LightLevel.Red - 1),
                100 * (s.LightLevel.Green / from.LightLevel.Green - 1),
                100 * (s.LightLevel.Blue / from.LightLevel.Blue - 1)
            };

            // A value the image does not have is shown as a dash
            string Number(double value, string format) => double.IsNaN(value) ? "-" : value.ToString(format, inv);

            // The exposure time offset, from the pairs of images at the same signal level and the two ISO values
            List<TestStep> lowestIsoSteps = steps.Where(s => s.Label == "REF" || s.Label == "SWEEP").ToList();
            List<(TestStep Long, TestStep Short)> pairs = steps.Where(s => s.Label == "SHORT")
                .Select(shortStep => (Long: lowestIsoSteps.FirstOrDefault(l => l.AimedPercent == shortStep.AimedPercent), Short: shortStep))
                .Where(pair => pair.Long != null).ToList();
            TimingFit fit = sweepStarted ? FitExposureOffset(pairs) : new TimingFit();
            double? offset = fit.Offset;
            double misfit = fit.LargestMisfitPercent;

            // A pair that sits further off the fitted line than the limit means the fit cannot be trusted:
            // the timing is then not judged, and nothing is taken out of the signal sweep
            bool timingReliable = !(misfit > limitPercent);

            // The timing error is judged at half the reference exposure time: a bright sky can need less time
            // than the gray card. In percent; negative when the real exposure is shorter than reported.
            double halfReference = reference.UsedSeconds / 2;
            double? timingError = offset != null && halfReference > 0 ? -100 * offset.Value / halfReference : null;

            // The offset that is reported and taken out of the signal sweep: none when the error is too small
            // to be told from a difference between the two ISO values (see SmallestTimingErrorPercent)
            double offsetSeconds = timingReliable && timingError != null
                && Math.Abs(timingError.Value) >= SmallestTimingErrorPercent ? offset.Value : 0;

            // The exposure times the timing fit covers, and the shortest of them at which the exposure time is
            // within the limit. An offset d is an error of d / t, so it is within the limit for every exposure
            // longer than d / limit. Nothing is said about exposures outside the covered range.
            double testedFrom = double.NaN, testedTo = double.NaN, trustedFrom = double.NaN;
            if (fit.Offset != null)
            {
                testedFrom = fit.Points.Min(p => p.ShortSeconds);
                testedTo = pairs.Max(pair => pair.Long.UsedSeconds);
                trustedFrom = Math.Max(testedFrom, Math.Abs(fit.Offset.Value) / (limitPercent / 100));
            }

            // The signal sweep is judged against the average of the reference image and its repeat at the end,
            // which halves the effect of a slow change in the light
            TestStep repeat = steps.FirstOrDefault(s => s.Label == "REPEAT");
            double[] referenceLevels = repeat == null ? Levels(reference)
                : Levels(reference).Zip(Levels(repeat), (first, last) => (first + last) / 2).ToArray();

            // Deviation of a step from the reference with the exposure time offset taken out, so that only the
            // sensor's response to the signal level is judged
            double TimeFactor(TestStep s) => offsetSeconds != 0 && s.UsedSeconds > 2 * Math.Abs(offsetSeconds)
                ? s.UsedSeconds / (s.UsedSeconds - offsetSeconds) : 1;
            double[] SignalDeviations(TestStep s) => Levels(s)
                .Select((level, c) => 100 * (level / referenceLevels[c] * TimeFactor(s) / TimeFactor(reference) - 1)).ToArray();

            // ---------- The checks ----------

            const string checkRow = "{0,-32} {1,6} {2,6} {3,6}  {4}";
            List<SensitivityCheckRow> checks = new();
            bool anyFail = false, anyMissing = false;

            // One row of the list of checks. A check with one value for all colors gives it as "single"; in the
            // text it is printed in the middle column.
            Color passColor = Color.FromArgb("#66BB6A"), failColor = Color.FromArgb("#EF5350"), otherColor = Color.FromArgb("#FFB74D");
            void AddRow(string name, string red, string green, string blue, string single, string result) =>
                checks.Add(new SensitivityCheckRow
                {
                    Name = name, Red = red, Green = green, Blue = blue, Single = single, Result = result,
                    ResultColor = result == "PASS" ? passColor : result == "FAIL" ? failColor : otherColor
                });

            // A check of the three colors: the largest deviation of each. A color with no judged image
            // is shown as a dash and does not count.
            void AddCheck(string what, double[] deviations)
            {
                if (deviations == null || deviations.All(double.IsNaN))
                {
                    anyMissing = true;
                    AddRow(what, "", "", "", "", "not tested");
                    return;
                }
                bool pass = deviations.Where(d => !double.IsNaN(d)).All(d => Math.Abs(d) <= limitPercent);
                anyFail |= !pass;
                AddRow(what, Number(deviations[0], "+0.0;-0.0"), Number(deviations[1], "+0.0;-0.0"),
                    Number(deviations[2], "+0.0;-0.0"), "", pass ? "PASS" : "FAIL");
            }

            // Signal level: each color is judged in the images where its own level is within the judged range,
            // against the two reference images and with any exposure time offset taken out
            double[] worst = { double.NaN, double.NaN, double.NaN };
            List<double> judgedLevels = new();
            foreach (TestStep s in steps.Where(s => s.Label == "SWEEP"))
            {
                double[] percents = ColorPercents(s);
                double[] d = SignalDeviations(s);
                for (int c = 0; c < 3; c++)
                {
                    if (percents[c] >= JudgedFloorPercent && percents[c] <= JudgedCeilingPercent)
                    {
                        judgedLevels.Add(percents[c]);
                        if (double.IsNaN(worst[c]) || Math.Abs(d[c]) > Math.Abs(worst[c]))
                        {
                            worst[c] = d[c];
                        }
                    }
                }
            }
            AddCheck("Pixel value" + (judgedLevels.Count > 0
                ? string.Format(inv, " {0:F0}% to {1:F0}% of range", judgedLevels.Min(), judgedLevels.Max()) : ""), sweepStarted ? worst : null);

            // Exposure timing: passes when the exposure time is within the limit at half the reference exposure
            // time, which is the same as being trusted down to that time or a shorter one
            if (timingError != null && timingReliable)
            {
                bool pass = Math.Abs(timingError.Value) <= limitPercent;
                anyFail |= !pass;
                AddRow(trustedFrom < testedTo
                        ? "Timing trusted down to " + (trustedFrom * 1000).ToString("G3", inv) + " ms"
                        : "Timing off at every tested exposure",
                    "", "", "", "", pass ? "PASS" : "FAIL");
            }
            else
            {
                anyMissing = true;
                AddRow("Exposure timing", "", "", "", "", timingError != null ? "not reliable" : "not tested");
            }

            // The reference image again at the end: a difference means the light changed, which makes the run not valid
            bool lightChanged = false;
            if (repeat != null)
            {
                double[] d = Deviations(repeat, reference);
                lightChanged = !d.All(x => Math.Abs(x) <= steadyLimitPercent);
                AddRow("Light steady", Number(d[0], "+0.0;-0.0"), Number(d[1], "+0.0;-0.0"),
                    Number(d[2], "+0.0;-0.0"), "", lightChanged ? "CHANGED" : "PASS");
            }

            // Flickering light: the strongest bands in any image with enough signal to show them. It makes the run not valid.
            List<TestStep> bandSteps = steps.Where(s => s.PercentOfRange >= JudgedFloorPercent).ToList();
            double bands = bandSteps.Count > 0 ? bandSteps.Max(s => s.BandStrength) : double.NaN;
            bool flicker = bands > bandLimitPercent;
            if (!double.IsNaN(bands))
            {
                AddRow("Bands from flicker", "", "", "", bands.ToString("F1", inv), flicker ? "FLICKER" : "PASS");
            }

            // Every image must come from the same camera at the same aperture
            List<string> cameras = steps.Select(s => s.CameraId).Distinct().ToList();
            List<string> apertures = steps.Select(s => s.Aperture)
                .Where(a => a != "?" && a != CaptureDiagnostics.NotReported).Distinct().ToList();
            bool sameCamera = cameras.Count == 1;
            bool sameAperture = apertures.Count <= 1;
            anyFail |= !(sameCamera && sameAperture);
            AddRow("Same camera", "", "", "", "", sameCamera ? "PASS" : "FAIL");
            // A phone that reports no aperture is not failed for it: its aperture is almost certainly fixed
            AddRow("Same aperture", "", "", "", "", !sameAperture ? "FAIL" : apertures.Count == 0 ? "not reported" : "PASS");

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
                AddRow("Two greens differ", "", "", "", greenDifference.ToString("F1", inv),
                    greenDifference <= limitPercent ? "PASS" : "FAIL");
            }
            else
            {
                anyMissing = true;
                AddRow("Two greens differ", "", "", "", "", "not tested");
            }

            (string result, string explanation) = !sweepStarted ? ("NOT RUN", stopReason ?? "The test stopped early.")
                : repeat == null ? ("NOT COMPLETE", stopReason ?? "The test stopped early.")
                : flicker ? ("NOT VALID", "The light flickers: there are bands across the image. Run the test in daylight, not under lamps.")
                : lightChanged ? ("NOT VALID", "The light changed during the test. Run it again.")
                : anyFail ? ("FAIL", "")
                : anyMissing ? ("INCOMPLETE", "Some checks could not be made.")
                : ("PASS", "");

            // ---------- The charts ----------

            // Signal level: every color of every sweep image at its own level, as judged
            ScatterChartDrawable signalChart = null;
            List<TestStep> sweepSteps = steps.Where(s => s.Label == "SWEEP").ToList();
            if (sweepStarted && sweepSteps.Count > 0)
            {
                Color[] dotColors = { Color.FromArgb("#FF5252"), Color.FromArgb("#69F0AE"), Color.FromArgb("#448AFF") };
                signalChart = new ScatterChartDrawable
                {
                    LogX = false, XMin = 0, XMax = 100, ShadeFrom = JudgedFloorPercent, ShadeTo = JudgedCeilingPercent, XTitle = "Pixel value (percent of range)"
                };
                foreach (TestStep s in sweepSteps)
                {
                    double[] percents = ColorPercents(s), d = SignalDeviations(s);
                    for (int c = 0; c < 3; c++)
                    {
                        if (percents[c] >= signalChart.XMin && !double.IsNaN(d[c]))
                        {
                            signalChart.Dots.Add(new ScatterChartDrawable.Dot { X = percents[c], Y = d[c], Color = dotColors[c] });
                        }
                    }
                }
                // The reference image, where each color's deviation is zero by definition
                double[] referencePercents = ColorPercents(reference);
                for (int c = 0; c < 3; c++)
                {
                    if (!double.IsNaN(referencePercents[c]))
                    {
                        signalChart.Dots.Add(new ScatterChartDrawable.Dot { X = referencePercents[c], Y = 0, Color = dotColors[c], Ring = true });
                    }
                }

                signalChart.DashedLines.Add(new() { (0, limitPercent), (100, limitPercent) });
                signalChart.DashedLines.Add(new() { (0, -limitPercent), (100, -limitPercent) });
                signalChart.FitYRange();
            }

            // Exposure time bar: colored over the exposure times the timing fit covers, gray elsewhere. The axis
            // runs over the exposure times the test may use, widened to hold the covered range.
            ExposureBarDrawable timingBar = null;
            if (fit.Offset != null)
            {
                timingBar = new ExposureBarDrawable
                {
                    Min = (axisMinSeconds > 0 ? Math.Min(axisMinSeconds, testedFrom) : testedFrom / 3) * 1000,
                    Max = (axisMaxSeconds > 0 ? Math.Max(axisMaxSeconds, testedTo) : testedTo * 3) * 1000,
                    Mark = reference.UsedSeconds * 1000,
                    MarkLabel = "this light: " + (reference.UsedSeconds * 1000).ToString("G3", inv) + " ms"
                };
                void AddSegment(double from, double to, string color)
                {
                    if (to > from)
                    {
                        timingBar.Segments.Add(new ExposureBarDrawable.Segment { From = from * 1000, To = to * 1000, Color = Color.FromArgb(color) });
                    }
                }
                if (!timingReliable)
                {
                    AddSegment(testedFrom, testedTo, "#FFB74D");                          // could not be measured
                }
                else
                {
                    AddSegment(testedFrom, Math.Min(trustedFrom, testedTo), "#EF5350");   // off by more than the limit
                    AddSegment(trustedFrom, testedTo, "#66BB6A");                         // within the limit

                    // Under the bar: how far off the exposure time is at each tested exposure time, from the fitted offset
                    double worstPercent = 100 * Math.Abs(fit.Offset.Value) / testedFrom;
                    for (int i = 0; i <= 40; i++)
                    {
                        double seconds = testedFrom * Math.Pow(testedTo / testedFrom, i / 40.0);
                        timingBar.Curve.Add((seconds * 1000, 100 * Math.Abs(fit.Offset.Value) / seconds));
                    }
                    timingBar.Limit = limitPercent;
                    timingBar.CurveTop = new[] { 3.0, 5, 10, 20, 50, 100 }.FirstOrDefault(axisTop => axisTop >= worstPercent, 100);
                }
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

            // A line under NOTES: printed in the text and kept for the page
            List<string> notes = new();
            void Note(string sentence)
            {
                notes.Add(sentence);
                Paragraph(sentence);
            }

            text.AppendLine(device);
            text.AppendLine();
            text.AppendLine($"=== RESULT: {result} ===");
            if (explanation != "")
            {
                Paragraph(explanation);
            }
            text.AppendLine();
            text.AppendLine(string.Format(inv, checkRow, "Check (largest deviation, %)", "Red", "Green", "Blue", "Result"));
            foreach (SensitivityCheckRow row in checks)
            {
                text.AppendLine(string.Format(inv, checkRow, row.Name, row.Red, row.Single != "" ? row.Single : row.Green, row.Blue, row.Result));
            }
            text.AppendLine();
            string limitsSentence = string.Format(inv, "Limit {0:F0}% ({1:F0}% for the light).", limitPercent, steadyLimitPercent);
            const string validSentence = "Images are at the phone's lowest ISO, as in a measurement. Valid only for the pixel values and exposure times listed. Repeat in brighter or dimmer light for others.";
            Paragraph(limitsSentence);
            Paragraph(validSentence);

            Section("NOTES");
            if (sweepStarted)
            {
                Note(string.Format(inv, "Lowest ISO: {0:F0}. Reference exposure: {1:0.###} ms.", reference.RequestedISO, reference.UsedSeconds * 1000));
            }
            if (rangeNote != "")
            {
                Note(rangeNote);
            }
            if (timingError != null && !timingReliable)
            {
                Note(string.Format(inv, "The short exposure images do not agree with each other (one is {0:F1}% off), so the exposure timing could not be measured. Flickering light is the usual cause: repeat in daylight.", misfit));
            }
            else if (timingError != null)
            {
                if (offsetSeconds != 0)
                {
                    Note(string.Format(inv, "Exposure is about {0:F0} microseconds {1} than the phone reports: more than {2:F0}% error below about {3:0.##} ms. The pixel value check has this taken out.",
                        Math.Abs(offsetSeconds) * 1e6, offsetSeconds > 0 ? "shorter" : "longer", limitPercent,
                        Math.Abs(offsetSeconds) * 1000 / (limitPercent / 100)));
                }
                if (trustedFrom < testedTo)
                {
                    Note(string.Format(inv, "Exposure time within {0:F0}% from {1:G3} ms to {2:G3} ms. ", limitPercent, trustedFrom * 1000, testedTo * 1000)
                        + (trustedFrom > testedFrom
                            ? string.Format(inv, "Shorter exposures are off by more than {0:F0}%, up to {1:0.#}% at {2:G3} ms.",
                                limitPercent, 100 * Math.Abs(fit.Offset.Value) / testedFrom, testedFrom * 1000)
                            : "Shorter exposures were not tested: repeat in brighter light for those."));
                }
                else if (timingReliable)
                {
                    Note(string.Format(inv, "Exposure time off by more than {0:F0}% at every tested exposure, up to {1:0.#}% at {2:G3} ms.",
                        limitPercent, 100 * Math.Abs(fit.Offset.Value) / testedFrom, testedFrom * 1000));
                }
            }
            if (!sameCamera)
            {
                Note("The camera changed during the test: " + string.Join(", ", cameras) + ".");
            }
            if (!sameAperture)
            {
                Note("The aperture changed during the test: " + string.Join(", ", apertures) + ".");
            }

            // Everything from here on is the tables, which the page shows under "Details"
            int detailsStart = text.Length;

            // The red / blue ratio is for the user to judge with a red or blue target
            if (patternStep != null)
            {
                string p = patternStep.Pattern;
                double red = patternStep.PositionCounts[p.IndexOf('R')];
                double blue = patternStep.PositionCounts[p.IndexOf('B')];

                Section($"COLOR PATTERN ({p}, {patternStep.Label} image)");
                text.AppendLine("Counts above black:");
                text.AppendLine(string.Format(inv, "{0,-9} {1:F1} and {2:F1}, {3}", "Green", greens[0], greens[1],
                    greensJudged ? string.Format(inv, "differ {0:F1}%", greenDifference) : "pixel values too low to compare"));
                text.AppendLine(string.Format(inv, "{0,-9} {1:F1}", "Red", red));
                text.AppendLine(string.Format(inv, "{0,-9} {1:F1}", "Blue", blue));
                text.AppendLine(string.Format(inv, "{0,-9} {1:F2}  (red target: above 1, blue: below 1)", "Red/blue", red / blue));
                if (greensJudged && greenDifference > limitPercent)
                {
                    text.AppendLine("The colors are not where the phone reports.");
                }
            }

            // The signal sweep steps below and above the judged levels. The counts are shown because at low
            // signal a steady offset of a count or two points to the black level.
            List<TestStep> edgeSteps = steps.Where(s => s.Label == "SWEEP"
                && (s.PercentOfRange < JudgedFloorPercent || s.PercentOfRange > JudgedCeilingPercent)).ToList();
            if (sweepStarted && edgeSteps.Count > 0)
            {
                const string edgeRow = "{0,6} {1,6} {2,6} {3,6}  {4,6} {5,6} {6,6}";
                Section("LOW AND HIGH PIXEL VALUES (information only)");
                text.AppendLine(offsetSeconds != 0
                    ? "Pixel value sweep against the reference images, timing error taken out:"
                    : "Pixel value sweep against the reference images:");
                text.AppendLine(string.Format(inv, edgeRow, "%range", "Red", "Green", "Blue", "Dev R", "Dev G", "Dev B"));
                foreach (TestStep s in edgeSteps)
                {
                    double[] d = SignalDeviations(s);
                    text.AppendLine(string.Format(inv, edgeRow, Number(s.PercentOfRange, "F1"),
                        Number(s.Counts.Red, "F0"), Number(s.Counts.Green, "F0"), Number(s.Counts.Blue, "F0"),
                        Number(d[0], "+0.0;-0.0"), Number(d[1], "+0.0;-0.0"), Number(d[2], "+0.0;-0.0")));
                }
            }

            Section("ALL IMAGES");
            text.AppendLine("Set = asked for, Used = reported by the camera.");
            text.AppendLine("Red, Green, Blue = counts above black. Level = light level.");
            text.AppendLine("Dev = percent from the reference image (REF), as measured.");
            text.AppendLine("Bands = how much more the rows vary than the columns, percent.");
            text.AppendLine();

            // The baseline exposure column is shown only when the phone reports one (iOS)
            bool showBaseline = steps.Any(s => !double.IsNaN(s.BaselineExposure));

            text.AppendLine(string.Format(inv, "{0,-6} {1,8} {2,8} ", "Step", "Set ISO", "Set ms")
                + (showBaseline ? string.Format(inv, "{0,8} ", "Base exp") : "")
                + string.Format(inv, "{0,10} {1,8} {2,6} {3,6} {4,6} {5,7} {6,12} {7,12} {8,12} {9,6} {10,6} {11,6} {12,6}  {13}",
                    "Used sens", "Used ms", "Red", "Green", "Blue", "%range",
                    "Level R", "Level G", "Level B", "Dev R", "Dev G", "Dev B", "Bands", "Notes"));
            foreach (TestStep s in steps)
            {
                string flag = s.PercentOfRange < 1 ? "LOW PIXEL VALUE. " : s.PercentOfRange > 90 ? "NEAR SATURATION. " : "";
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
                    + string.Format(inv, "{0,10:F1} {1,8:F3} {2,6:F0} {3,6:F0} {4,6:F0} {5,7} {6,12:G5} {7,12:G5} {8,12:G5} {9,6:+0.0;-0.0} {10,6:+0.0;-0.0} {11,6:+0.0;-0.0} {12,6:F1}  {13}{14}",
                        s.UsedSensitivity, s.UsedSeconds * 1000, s.Counts.Red, s.Counts.Green, s.Counts.Blue, Number(s.PercentOfRange, "F1"),
                        s.LightLevel.Red, s.LightLevel.Green, s.LightLevel.Blue,
                        deviations[0], deviations[1], deviations[2], s.BandStrength, flag, s.Extra));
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

            return new SensitivityTestResults
            {
                Text = text.ToString(),
                Result = result,
                ResultColor = BannerColor(result),
                Explanation = explanation,
                Checks = checks,
                LimitsText = limitsSentence + " " + validSentence,
                NotesText = string.Join("\n", notes),
                SignalChart = signalChart,
                TimingBar = timingBar,
                DetailsText = text.ToString(detailsStart, text.Length - detailsStart).Trim('\r', '\n'),
                DeviceText = device
            };
        }
    }
}
