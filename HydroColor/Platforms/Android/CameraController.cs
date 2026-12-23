using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.OS;
using Android.Views;
using Image = Android.Media.Image;
using Size = Android.Util.Size;
using Java.Nio;
using Android.Graphics;
using Android.Content;
using HydroColor.Models;
using HydroColor.Services;
using HydroColor.Platforms.Android.Callbacks;
using Java.Util;
using Java.Lang;

namespace HydroColor.Platforms.Android
{
    public class CameraController
    {
        public event EventHandler<ImageCaptureEventArgs> ImageCaptureCompletedEvent;

        // Raised after the preview could not be started and the camera has been closed
        public event EventHandler PreviewFailedEvent;
        public HydroColorRawImageData mImageDataModel;

        AutoFitTextureView mTextureView;
        Surface mOutputSurface;

        // The camera picture size chosen for the preview. Android resets the preview surface to the view's own
        // size whenever the view is resized, so this is applied again just before the camera session is created.
        Size mPreviewSize;

        HandlerThread mBackgroundThread;
        Handler mBackgroundHandler;

        readonly object mCameraStateLock = new object();
        CameraDevice mCameraDevice;
        CameraCharacteristics mCharacteristics;

        // The camera that was opened, and the manager used to look up camera characteristics
        string mCameraId;
        CameraManager mCameraManager;

        CameraCaptureSession mCaptureSession;
        CaptureRequest mCaptureRequest;

        CameraCaptureListener mCaptureListener;

        ImageReader mJpegImageReader;
        ImageReader mRawImageReader;

        TotalCaptureResult mTotalCaptureResult;

        // true from the moment a capture is requested until it completes or fails
        bool mCaptureInProgress;

        // true from OpenCamera until CloseCamera. CloseCamera also runs when the camera
        // is disconnected or reports an error, so this is false after the camera is lost.
        public bool IsOpen { get; private set; }

        // When true the preview keeps running after a capture, so several captures can be taken in a row
        // (sensitivity test). False for a normal measurement, where the page closes after one capture.
        public bool KeepRunningAfterCapture { get; set; }

        public CameraCharacteristics GetRearFacingCameraCharacteristics()
        {
            // Search for a compatible camera 
            CameraManager cameraManager = (CameraManager)Platform.CurrentActivity.GetSystemService(Context.CameraService);
            string cameraID = GetCompatibleCameraID(cameraManager);

            if (string.IsNullOrEmpty(cameraID))
            {
                return null;
            }
            else
            {
                return cameraManager.GetCameraCharacteristics(cameraID);
            }

        }

        public bool OpenCamera()
        {

            // Search for a compatible camera 
            CameraManager cameraManager = (CameraManager)Platform.CurrentActivity.GetSystemService(Context.CameraService);
            string cameraID = GetCompatibleCameraID(cameraManager);
            if (string.IsNullOrEmpty(cameraID))
            {
                throw new System.NotSupportedException("No camera found on the device");
            }

            mCharacteristics = cameraManager.GetCameraCharacteristics(cameraID);
            mCameraId = cameraID;
            mCameraManager = cameraManager;

            CameraStateListener StateCallback = new CameraStateListener
            {
                OnOpenedAction = camera =>
                {
                    lock (mCameraStateLock)
                    {
                        // The page was left (or the app backgrounded) before the camera finished opening: close it again
                        if (!IsOpen)
                        {
                            try { camera.Close(); } catch { }
                            return;
                        }
                        mCameraDevice = camera;
                        StartCaptureSessionPreview();
                    }
                },
                OnDisconnectedAction = camera =>
                {
                    CloseCamera();
                    ReportCaptureFailed("The camera was disconnected.");
                },
                OnErrorAction = (camera, error) =>
                {
                    CloseCamera();
                    ReportCaptureFailed($"The camera reported an error ({error}).");
                },
                OnClosedAction = camera =>
                {
                }
            };

            // Open the camera. Marked open before asking for it, so a fast "opened" callback sees it.
            IsOpen = true;
            StartBackgroundThread();
            try
            {
                cameraManager.OpenCamera(cameraID, StateCallback, mBackgroundHandler);
            }
            catch
            {
                IsOpen = false;
                StopBackgroundThread();
                throw;
            }

            return true;
        }

        public string GetCompatibleCameraID(CameraManager cameraManager)
        {
            foreach (string cameraId in cameraManager.GetCameraIdList())
            {
                CameraCharacteristics characteristics = cameraManager.GetCameraCharacteristics(cameraId);

                // Verify the camera is the back facing camera
                var facing = (int)characteristics.Get(CameraCharacteristics.LensFacing);
                if (facing != (int)LensFacing.Back)
                {
                    continue;
                }

                // Check if camera supports RAW images
                if (!ReadArray<int>(characteristics.Get(
                        CameraCharacteristics.RequestAvailableCapabilities)).Contains(
                        (int)RequestAvailableCapabilities.Raw))
                {
                    continue;
                }

                return cameraId;
            }

            return null;
        }

        
        void StartCaptureSessionPreview()
        {

            // A new preview autofocuses again
            mLensParked = false;

            // The view may have been resized since the size was set, which resets the surface to the view's size
            ApplyPreviewBufferSize();

            // This is the output Surface we need to start preview.
            // Kept in local variables as well, so the session below always uses the camera and surface it was created with.
            Surface previewSurface = new Surface(mTextureView.SurfaceTexture);
            mOutputSurface = previewSurface;
            CameraDevice sessionCamera = mCameraDevice;

            OnImageAvailableListener mOnImageAvailableListener = new OnImageAvailableListener
            {
                OnImageAvailableAction = reader =>
                {
                    try
                    {
                        OnImageAvailable(reader);
                    }
                    catch (System.Exception ex)
                    {
                        ReportCaptureFailed(ex.Message);
                    }
                }
            };

            mRawImageReader = CreateImageReader(mOnImageAvailableListener, ImageFormatType.RawSensor);
            mJpegImageReader = CreateImageReader(mOnImageAvailableListener, ImageFormatType.Jpeg);
            CreateCaptureRequest();

            // The preview request is built now, from the same surface object that is given to the session below
            CaptureRequest.Builder previewBuilder = sessionCamera.CreateCaptureRequest(CameraTemplate.Preview);
            previewBuilder.AddTarget(previewSurface);
            SetCenterMetering(previewBuilder);
            CaptureRequest previewRequest = previewBuilder.Build();

            CameraPreviewStateListener cameraPreviewStateListener = new CameraPreviewStateListener
            {
                OnConfiguredAction = cameraCaptureSession =>
                {
                    lock (mCameraStateLock)
                    {
                        // The camera was closed, or closed and opened again, while this session was being set up
                        if (mCameraDevice == null || mCameraDevice != sessionCamera)
                        {
                            try { cameraCaptureSession.Close(); } catch { }
                            return;
                        }

                        try
                        {
                            cameraCaptureSession.SetRepeatingRequest(previewRequest, null, mBackgroundHandler);
                            mCaptureSession = cameraCaptureSession;
                            return;
                        }
                        catch (System.Exception ex)
                        {
                            // Seen on Android 17: the session is configured but the preview request is refused.
                            // The camera is closed and reopened below.
                            try { global::Android.Util.Log.Error("HydroColor", "Camera preview could not be started: " + ex.Message); } catch { }
                        }
                    }

                    // The preview could not be started. Close the camera rather than let the error end the app,
                    // and tell the page so it can open the camera again.
                    CloseCamera();
                    PreviewFailedEvent?.Invoke(this, EventArgs.Empty);
                },
                OnConfigureFailedAction = captureSession =>
                {
                    // Android refused the session, for example because the preview view was resized while the
                    // session was being set up. Close the camera and tell the page so it can open it again.
                    try { global::Android.Util.Log.Error("HydroColor", "Camera session configuration failed"); } catch { }
                    CloseCamera();
                    PreviewFailedEvent?.Invoke(this, EventArgs.Empty);
                },
                OnClosedAction = captureSession =>
                {
                }
               
            };

            /* ***********************************************************
            * CreateCaptureSession constructor with multiple arguments is deprecated.
            * It has been replaced by passing a SessionConfiguration (as below).
            * However, I'm using the deprecated version, so it is backward compatable with older 
            * android devices.
            *
                SessionConfiguration config = new SessionConfiguration((int)SessionType.Regular,
                new List<OutputConfiguration>() {
                new OutputConfiguration(mOutputSurface),
                new OutputConfiguration(mJpegImageReader.Surface),
                new OutputConfiguration(mRawImageReader.Surface)},
                Executors.NewSingleThreadExecutor(),
                cameraPreviewStateListener
                );

                mCameraDevice.CreateCaptureSession(config);
            */

            // Create a CameraCaptureSession for camera preview.
            mCameraDevice.CreateCaptureSession(new List<Surface>() {
                    previewSurface,
                    mJpegImageReader.Surface,
                    mRawImageReader.Surface},
                    cameraPreviewStateListener, mBackgroundHandler);

            /**************************************************************/
        }

        void CreateCaptureRequest()
        {
            CaptureRequest.Builder captureBuilder = mCameraDevice.CreateCaptureRequest(CameraTemplate.StillCapture);
            captureBuilder.AddTarget(mJpegImageReader.Surface);
            captureBuilder.AddTarget(mRawImageReader.Surface);
            captureBuilder.Set(CaptureRequest.JpegOrientation, (int)mCharacteristics.Get(CameraCharacteristics.SensorOrientation));
            SetInfinityFocus(captureBuilder);
            SetCenterMetering(captureBuilder);
            mCaptureRequest = captureBuilder.Build();

            mCaptureListener = new CameraCaptureListener
            {
                OnCaptureStartedAction = (session, request, timestamp, frameNumber) => { },
                OnCaptureCompletedAction = (session, request, result) =>
                {
                    mTotalCaptureResult = result;
                    /*
                     * There is a timing issue around when a capture is fully completed (i.e. raw image, jpeg image, and meta data all available)
                     * OnCaptureCompleted is sometimes fired before OnImageAvailable is fired for the jpeg image.
                     * So we need to check if the ImageDataModel is complete in both OnCaptureCompleted and in OnImageAvailable
                     * and only proceed if all the data is available
                     */
                    try
                    {
                        if (mImageDataModel.RawImagePixelData != null && mImageDataModel.JpegImage != null && mTotalCaptureResult != null)
                        {
                            OnImageCaptureCompleted();
                        }
                    }
                    catch (System.Exception ex)
                    {
                        ReportCaptureFailed(ex.Message);
                    }
                },
                OnCaptureFailedAction = (session, request, failure) =>
                {
                    ReportCaptureFailed("The camera reported that the capture failed.");
                },
                OnCaptureSequenceCompletedAction = (session, sequenceID, frameNumber) => {  }
            };
        }

        ImageReader CreateImageReader(OnImageAvailableListener imageAvailableListener, ImageFormatType imageFormat)
        {
            StreamConfigurationMap map = (StreamConfigurationMap)mCharacteristics.Get(CameraCharacteristics.ScalerStreamConfigurationMap);
            Size[] sizes = map.GetOutputSizes((int)imageFormat);

            Size imageSize;
            if (imageFormat == ImageFormatType.RawSensor)
            {
                // Get largest raw image
                imageSize = sizes.OrderByDescending(element => element.Width * element.Height).First();
            }
            else
            {
                // The thumbnail has the same shape as the raw image, so it shows the same picture as the preview
                // (a 16:9 size would cut off the sides). The smallest such size at least 512 high is used;
                // if none is that high, the largest. Sizes above 1536 high are not used for a thumbnail.
                Size rawSize = map.GetOutputSizes((int)ImageFormatType.RawSensor).OrderByDescending(element => element.Width * element.Height).First();
                double wantedRatio = (double)rawSize.Width / rawSize.Height;
                List<Size> sameShape = sizes.Where(s => System.Math.Abs((double)s.Width / s.Height - wantedRatio) <= 0.02 * wantedRatio
                                                        && s.Height <= 1536).ToList();

                if (sameShape.Count > 0)
                {
                    List<Size> highEnough = sameShape.Where(s => s.Height >= 512).ToList();
                    imageSize = highEnough.Count > 0
                        ? highEnough.OrderBy(s => s.Width * s.Height).First()
                        : sameShape.OrderByDescending(s => s.Width * s.Height).First();
                }
                else
                {
                    // no suitable size with the raw image's shape: choose as before
                    imageSize = sizes.OrderBy(x => System.Math.Abs(x.Width * (x.Height - 512))).First();
                }
            }

            ImageReader imageReader = ImageReader.NewInstance(imageSize.Width, imageSize.Height, imageFormat, 1);
            imageReader.SetOnImageAvailableListener(imageAvailableListener, mBackgroundHandler);

            return imageReader;
        }

        public void TakeRAWImage()
        {
            StartCapture(mCaptureRequest, true);
        }

        // Takes a raw image with the ISO and exposure time given, instead of automatic exposure (sensitivity test)
        public void TakeRAWImage(double iso, double exposureSeconds)
        {
            StartCapture(BuildManualRequest((int)System.Math.Round(iso), (long)(exposureSeconds * 1e9)), false);
        }

        // A capture with the ISO and exposure time given, instead of automatic exposure
        CaptureRequest BuildManualRequest(int iso, long exposureNanoseconds)
        {
            CaptureRequest.Builder builder = mCameraDevice.CreateCaptureRequest(CameraTemplate.StillCapture);
            builder.AddTarget(mJpegImageReader.Surface);
            builder.AddTarget(mRawImageReader.Surface);
            builder.Set(CaptureRequest.JpegOrientation, (int)mCharacteristics.Get(CameraCharacteristics.SensorOrientation));
            builder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.Off);
            builder.Set(CaptureRequest.SensorSensitivity, iso);
            builder.Set(CaptureRequest.SensorExposureTime, exposureNanoseconds);
            SetInfinityFocus(builder);
            return builder.Build();
        }

        // Sets the automatic exposure for the measured square at the centre of the raw image instead of the
        // whole picture. Phones without exposure metering regions are left as they are.
        void SetCenterMetering(CaptureRequest.Builder builder)
        {
            try
            {
                if ((int)mCharacteristics.Get(CameraCharacteristics.ControlMaxRegionsAe) < 1)
                {
                    return;
                }

                // The region is given in pixels from the top-left of the sensor's active area. The measured
                // square is centred on the raw image (the whole pixel array), which the active area sits inside.
                global::Android.Graphics.Rect active = (global::Android.Graphics.Rect)mCharacteristics.Get(CameraCharacteristics.SensorInfoActiveArraySize);
                Size pixels = (Size)mCharacteristics.Get(CameraCharacteristics.SensorInfoPixelArraySize);
                int side = (int)(System.Math.Min(pixels.Width, pixels.Height) * BayerPatternDemosaic.MeasuredSquareFraction);
                side = System.Math.Min(side, System.Math.Min(active.Width(), active.Height()));
                int left = pixels.Width / 2 - side / 2 - active.Left;
                int top = pixels.Height / 2 - side / 2 - active.Top;
                left = System.Math.Max(0, System.Math.Min(left, active.Width() - side));
                top = System.Math.Max(0, System.Math.Min(top, active.Height() - side));

                MeteringRectangle square = new MeteringRectangle(left, top, side, side, MeteringRectangle.MeteringWeightMax);
                builder.Set(CaptureRequest.ControlAeRegions, new MeteringRectangle[] { square });
            }
            catch (System.Exception ex)
            {
                try { global::Android.Util.Log.Error("HydroColor", "The exposure metering region could not be set: " + ex.Message); } catch { }
            }
        }

        // Fixes the focus at infinity, so the light reaching the sensor does not depend on where the
        // autofocus settled (focusing on a near gray card loses several percent). Phones with a fixed
        // lens, or without manual focus, are left as they are. Returns true if the focus was fixed.
        bool SetInfinityFocus(CaptureRequest.Builder builder)
        {
            try
            {
                float nearestFocus = (float)mCharacteristics.Get(CameraCharacteristics.LensInfoMinimumFocusDistance);
                int[] focusModes = ReadArray<int>(mCharacteristics.Get(CameraCharacteristics.ControlAfAvailableModes));
                if (nearestFocus <= 0 || !focusModes.Contains((int)ControlAFMode.Off))
                {
                    return false;
                }
                builder.Set(CaptureRequest.ControlAfMode, (int)ControlAFMode.Off);
                builder.Set(CaptureRequest.LensFocusDistance, 0f);   // 0 = infinity
                return true;
            }
            catch
            {
                return false;
            }
        }

        // The longest the capture waits for the lens and the exposure before taking the image anyway
        const int LensWaitLimitMs = 1500;

        // Identifies the capture being waited for, so a time limit left over from an earlier capture does nothing
        int mLensWaitId;
        volatile bool mWaitingForLens;

        // What the preview reported in its last frame before the capture (shown in diagnostics). A manual
        // exposure taken straight after an automatic one keeps the automatic one's values.
        string mPreviewMeteringRegion;
        string mPreviewExposureState;
        int mPreviewIso;
        long mPreviewExposureNanoseconds;

        // true while the preview is running with the lens fixed at infinity (after a capture's wait, when the
        // preview was kept running), so a following manual capture does not wait for the lens again
        bool mLensParked;

        // The preview autofocuses, so the user sees a sharp picture. For the capture the lens is first moved to
        // infinity by switching the preview to fixed focus; the image is taken once the camera reports that the
        // lens has stopped there (and, for automatic exposure, that the exposure has settled), or at the time limit.
        void StartCapture(CaptureRequest request, bool automaticExposure)
        {
            mImageDataModel = new HydroColorRawImageData();
            mTotalCaptureResult = null;
            mCaptureInProgress = true;

            int waitId = ++mLensWaitId;
            mWaitingForLens = false;

            // The preview request used while waiting: the same metering as the preview, with the lens at infinity
            bool lensMoves = false;
            CaptureRequest waitRequest = null;
            try
            {
                CaptureRequest.Builder waitBuilder = mCameraDevice.CreateCaptureRequest(CameraTemplate.Preview);
                waitBuilder.AddTarget(mOutputSurface);
                SetCenterMetering(waitBuilder);
                lensMoves = SetInfinityFocus(waitBuilder);
                waitRequest = waitBuilder.Build();
            }
            catch
            {
            }

            // Nothing to wait for: a manual exposure when the lens cannot be moved, or is already at infinity
            // from the capture before
            if (waitRequest == null || (!automaticExposure && (!lensMoves || mLensParked)))
            {
                SubmitCapture(request);
                return;
            }

            mPreviewMeteringRegion = null;
            mPreviewExposureState = null;
            mPreviewIso = 0;
            mPreviewExposureNanoseconds = 0;

            int resultsSeen = 0;
            TotalCaptureResult lastPreview = null;
            System.Diagnostics.Stopwatch waited = System.Diagnostics.Stopwatch.StartNew();

            // Runs on the camera's background thread, from a preview result or from the time limit, whichever is first
            System.Action captureNow = () =>
            {
                if (!mWaitingForLens || waitId != mLensWaitId)
                {
                    return;
                }
                mWaitingForLens = false;

                // The preview's last values. Each is read on its own; one the phone does not report is left empty.
                if (lastPreview != null)
                {
                    try { mPreviewIso = (int)lastPreview.Get(CaptureResult.SensorSensitivity); } catch { }
                    try { mPreviewExposureNanoseconds = (long)lastPreview.Get(CaptureResult.SensorExposureTime); } catch { }
                    try { mPreviewExposureState = Describe(lastPreview.Get(CaptureResult.ControlAeState), "inactive", "searching", "converged", "locked", "flash required", "precapture"); } catch { }
                    try { mPreviewMeteringRegion = string.Join(" ", ReadArray<MeteringRectangle>(lastPreview.Get(CaptureResult.ControlAeRegions)).Select(m => m.ToString())); } catch { }
                }

                // If the preview keeps running after this capture, the lens stays at infinity for the next one
                mLensParked = lensMoves && KeepRunningAfterCapture;

                try { global::Android.Util.Log.Info("HydroColor", $"Lens wait before capture: {waited.ElapsedMilliseconds} ms, {resultsSeen} frames, preview ISO {mPreviewIso}, {mPreviewExposureNanoseconds} ns, exposure state {mPreviewExposureState}"); } catch { }
                try
                {
                    SubmitCapture(request);
                }
                catch (System.Exception ex)
                {
                    ReportCaptureFailed(ex.Message);
                }
            };

            CameraCaptureListener lensListener = new CameraCaptureListener
            {
                OnCaptureStartedAction = (session, lensReq, timestamp, frameNumber) => { },
                OnCaptureCompletedAction = (session, lensReq, result) =>
                {
                    resultsSeen++;
                    lastPreview = result;
                    if ((!lensMoves || LensAtInfinity(result, resultsSeen)) && (!automaticExposure || ExposureSettled(result)))
                    {
                        captureNow();
                    }
                },
                OnCaptureFailedAction = (session, lensReq, failure) => { },
                OnCaptureSequenceCompletedAction = (session, sequenceID, frameNumber) => { }
            };

            mWaitingForLens = true;
            try
            {
                mCaptureSession.SetRepeatingRequest(waitRequest, lensListener, mBackgroundHandler);
                mBackgroundHandler.PostDelayed(captureNow, LensWaitLimitMs);
            }
            catch
            {
                // The lens could not be moved through the preview. The capture request itself still asks for infinity.
                mWaitingForLens = false;
                SubmitCapture(request);
            }
        }

        void SubmitCapture(CaptureRequest request)
        {
            lock (mCameraStateLock)
            {
                if (mCaptureSession == null)
                {
                    throw new System.InvalidOperationException("The camera was closed before the image was taken.");
                }
                if (!KeepRunningAfterCapture)
                {
                    mCaptureSession.StopRepeating();
                    mLensParked = false;
                }
                // After capture is completed callbacks in both CaptureCallback and OnImageAvailableListener are called
                mCaptureSession.Capture(request, mCaptureListener, mBackgroundHandler);
            }
        }

        // True when the camera reports the lens stopped at infinity. A phone that does not report the lens
        // is given 15 preview frames (about half a second).
        static bool LensAtInfinity(CaptureResult result, int resultsSeen)
        {
            try
            {
                var state = result.Get(CaptureResult.LensState);
                var distance = result.Get(CaptureResult.LensFocusDistance);
                if (state == null || distance == null)
                {
                    return resultsSeen >= 15;
                }
                return (int)state == 0 /* stationary */ && (float)distance <= 0.05f /* 20 m or beyond */;
            }
            catch
            {
                return resultsSeen >= 15;
            }
        }

        // True when automatic exposure reports it has settled (converged, locked, or converged but wanting a flash),
        // or does not report its state
        static bool ExposureSettled(CaptureResult result)
        {
            try
            {
                var state = result.Get(CaptureResult.ControlAeState);
                if (state == null)
                {
                    return true;
                }
                int value = (int)state;
                return value == 2 || value == 3 || value == 4;
            }
            catch
            {
                return true;
            }
        }

        // On Android the manual settings apply to one capture only, so there is nothing to restore
        public void RestoreAutoExposure()
        {
        }

        // The ISO and exposure time range for captures with settings chosen by the app.
        // Call after OpenCamera.
        public ManualExposureLimits GetManualExposureLimits()
        {
            ManualExposureLimits limits = new();

            limits.Supported = ReadArray<int>(mCharacteristics.Get(CameraCharacteristics.RequestAvailableCapabilities))
                .Contains((int)RequestAvailableCapabilities.ManualSensor);
            if (!limits.Supported)
            {
                return limits;
            }

            global::Android.Util.Range isoRange = (global::Android.Util.Range)mCharacteristics.Get(CameraCharacteristics.SensorInfoSensitivityRange);
            global::Android.Util.Range exposureRange = (global::Android.Util.Range)mCharacteristics.Get(CameraCharacteristics.SensorInfoExposureTimeRange);
            limits.MinISO = (int)isoRange.Lower;
            limits.MaxISO = (int)isoRange.Upper;
            limits.MinExposureSeconds = (long)exposureRange.Lower / 1e9;
            limits.MaxExposureSeconds = (long)exposureRange.Upper / 1e9;

            Java.Lang.Object maxAnalog = mCharacteristics.Get(CameraCharacteristics.SensorMaxAnalogSensitivity);
            if (maxAnalog != null)
            {
                limits.MaxAnalogISO = (int)maxAnalog;
            }

            return limits;
        }

        void OnImageAvailable(ImageReader reader)
        {
            Image newImage = reader.AcquireNextImage();
            Image.Plane[] planes = newImage.GetPlanes();
            ByteBuffer buff = planes[0].Buffer;
            buff.Rewind();
            byte[] imageData = new byte[buff.Remaining()];
            buff.Get(imageData, 0, imageData.Length);

            if (newImage.Format == ImageFormatType.RawSensor)
            {
                mImageDataModel.RawImagePixelData = imageData;
                mImageDataModel.RowStride = planes[0].RowStride;
                mImageDataModel.ImageWidth = newImage.Width;
                mImageDataModel.ImageHeight = newImage.Height;
              
            }
            else if (newImage.Format == ImageFormatType.Jpeg)
            {
                mImageDataModel.JpegImage = ShrinkThumbnail(imageData);
            }

            newImage.Close();
            newImage.Dispose();
            planes[0].Dispose();
            buff.Dispose();

            /*
            * There is a timing issue around when a capture is fully completed (i.e. raw image, jpeg image, and meta data all available)
            * OnCaptureCompleted is sometimes fired before OnImageAvailable is fired for the jpeg image.
            * So we need to check if the ImageDataModel is complete in both OnCaptureCompleted and in OnImageAvailable
            * and only proceed if all the data is available
            */
            if (mImageDataModel.RawImagePixelData != null && mImageDataModel.JpegImage != null && mTotalCaptureResult != null)
            {
                OnImageCaptureCompleted();
            }
        }

        // Reduces the camera's JPEG to a small thumbnail, longest side 512 pixels as on iOS, keeping the
        // camera's metadata (exposure, date, orientation and so on). The picture is only used for display.
        // Returns the original if anything goes wrong.
        static byte[] ShrinkThumbnail(byte[] jpeg)
        {
            const int maxSide = 512;

            try
            {
                // The picture's size, without decoding it
                BitmapFactory.Options bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
                BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length, bounds);
                int longestSide = System.Math.Max(bounds.OutWidth, bounds.OutHeight);
                if (longestSide <= maxSide)
                {
                    return jpeg; // already small, or the size could not be read
                }

                // The metadata block is copied unchanged. Without it the picture's orientation would be lost,
                // so in that case the original is kept.
                byte[] metadata = FindMetadataSegment(jpeg);
                if (metadata == null)
                {
                    return jpeg;
                }

                // Decode at a reduced size (a power of two), then scale to the exact size
                int sampleSize = 1;
                while (longestSide / (sampleSize * 2) >= maxSide)
                {
                    sampleSize *= 2;
                }

                using Bitmap decoded = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length, new BitmapFactory.Options { InSampleSize = sampleSize });
                if (decoded == null)
                {
                    return jpeg;
                }

                float scale = System.Math.Min(1f, (float)maxSide / System.Math.Max(decoded.Width, decoded.Height));
                Matrix transform = new Matrix();
                transform.PostScale(scale, scale);

                using Bitmap thumbnail = Bitmap.CreateBitmap(decoded, 0, 0, decoded.Width, decoded.Height, transform, true);
                using MemoryStream output = new MemoryStream();
                thumbnail.Compress(Bitmap.CompressFormat.Jpeg, 85, output);
                byte[] small = output.ToArray();

                // The new file: its first two bytes (start of a JPEG), the metadata block, then the rest
                byte[] result = new byte[small.Length + metadata.Length];
                System.Array.Copy(small, 0, result, 0, 2);
                System.Array.Copy(metadata, 0, result, 2, metadata.Length);
                System.Array.Copy(small, 2, result, 2 + metadata.Length, small.Length - 2);
                return result;
            }
            catch
            {
                return jpeg;
            }
        }

        // Returns the metadata block of a JPEG (its Exif segment, including the segment's marker),
        // or null if there is none
        static byte[] FindMetadataSegment(byte[] jpeg)
        {
            if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            {
                return null; // not a JPEG
            }

            int position = 2;
            while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF)
            {
                int marker = jpeg[position + 1];
                if (marker == 0xDA || marker == 0xD9)
                {
                    break; // the picture data starts here; no metadata block was found before it
                }

                int length = (jpeg[position + 2] << 8) | jpeg[position + 3]; // includes these two length bytes
                if (length < 2 || position + 2 + length > jpeg.Length)
                {
                    break;
                }

                bool isMetadata = marker == 0xE1 && length >= 8 &&
                                  jpeg[position + 4] == 'E' && jpeg[position + 5] == 'x' &&
                                  jpeg[position + 6] == 'i' && jpeg[position + 7] == 'f';
                if (isMetadata)
                {
                    byte[] segment = new byte[length + 2];
                    System.Array.Copy(jpeg, position, segment, 0, segment.Length);
                    return segment;
                }

                position += 2 + length;
            }

            return null;
        }

        private void OnImageCaptureCompleted()
        {

            // SensorDynamicBlackLevel may be more accurate, but not availible on older operating systems
            // ((float[]) result.Get(CaptureResult.SensorDynamicBlackLevel)).Cast<UInt16>().ToArray();
            // The camera that was opened can be a "logical" camera made of several physical cameras (lenses).
            // The raw image comes from whichever physical camera was active, and each has its own Bayer
            // pattern and black level, so these are read from the camera that produced this image.
            // The active physical camera is only reported on Android 10 (API 29) and later; on older
            // versions, and for cameras that are not logical cameras, the opened camera is used.
            CameraCharacteristics imageCharacteristics = mCharacteristics;
            string imageCameraId = mCameraId;
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                string activePhysicalId = mTotalCaptureResult.Get(CaptureResult.LogicalMultiCameraActivePhysicalId)?.ToString();
                if (!string.IsNullOrEmpty(activePhysicalId))
                {
                    imageCharacteristics = mCameraManager.GetCameraCharacteristics(activePhysicalId);
                    imageCameraId = activePhysicalId;
                }
            }
            mImageDataModel.CameraId = imageCameraId;

            BlackLevelPattern SensorBlackLevel = (BlackLevelPattern)imageCharacteristics.Get(CameraCharacteristics.SensorBlackLevelPattern);

            SensorInfoColorFilterArrangement pixelFormat = (SensorInfoColorFilterArrangement)(int)imageCharacteristics.Get(CameraCharacteristics.SensorInfoColorFilterArrangement);
            BayerFilterType bayerFilter;
            switch (pixelFormat)
            {
                case SensorInfoColorFilterArrangement.Bggr: /* Bayer 10-bit Little-Endian, packed in 16-bits, ordered B G B G... alternating with G R G R... */
                    bayerFilter = BayerFilterType.BGGR;
                    break;
                case SensorInfoColorFilterArrangement.Gbrg: /* Bayer 10-bit Little-Endian, packed in 16-bits, ordered G B G B... alternating with R G R G... */
                    bayerFilter = BayerFilterType.GBRG;
                    break;
                case SensorInfoColorFilterArrangement.Grbg: /* Bayer 10-bit Little-Endian, packed in 16-bits, ordered G R G R... alternating with B G B G... */
                    bayerFilter = BayerFilterType.GRBG;
                    break;
                case SensorInfoColorFilterArrangement.Rggb: /* Bayer 10-bit Little-Endian, packed in 16-bits, ordered R G R G... alternating with G B G B... */
                    bayerFilter = BayerFilterType.RGGB;
                    break;
                default:
                    bayerFilter = BayerFilterType.Unknown;
                    break;
            }

            // A sensor that is not a Bayer color sensor (monochrome, near-infrared, or one that delivers combined RGB)
            // cannot be split into red, green and blue. The capture is stopped instead of giving a wrong result.
            if (bayerFilter == BayerFilterType.Unknown)
            {
                ReportCaptureFailed($"This camera's sensor is not a type HydroColor can measure with (color arrangement: {pixelFormat}).");
                return;
            }

            // The black level is reported for each position of the 2x2 Bayer pattern.
            // GetChannelBlackLevels assigns the positions to red, green and blue using the Bayer pattern
            // (the two green positions are averaged, as the green pixels are).
            // For an unknown pattern the black level is left at zero.
            ColorChannelData<double> BlackLevel = new();
            if (bayerFilter != BayerFilterType.Unknown)
            {
                double[] blackLevelTile =
                {
                    SensorBlackLevel.GetOffsetForIndex(0, 0),   // top-left     (args are column, row)
                    SensorBlackLevel.GetOffsetForIndex(1, 0),   // top-right
                    SensorBlackLevel.GetOffsetForIndex(0, 1),   // bottom-left
                    SensorBlackLevel.GetOffsetForIndex(1, 1)    // bottom-right
                };
                BlackLevel = BayerPatternDemosaic.GetChannelBlackLevels(blackLevelTile, bayerFilter);
            }

            mImageDataModel.BayerFilterPattern = bayerFilter;
            mImageDataModel.BlackLevel = BlackLevel;
            mImageDataModel.ExposureTime = (float)mTotalCaptureResult.Get(CaptureResult.SensorExposureTime) / 1000000000;
            mImageDataModel.SensorSensitivity = (int)mTotalCaptureResult.Get(CaptureResult.SensorSensitivity);
            mImageDataModel.CameraISO = mImageDataModel.SensorSensitivity;

            // The raw value of a saturated pixel, for the too-bright check; left empty if the phone does not report it
            try { mImageDataModel.WhiteLevel = (int)imageCharacteristics.Get(CameraCharacteristics.SensorInfoWhiteLevel); } catch { }

            // Diagnostics are gathered only in diagnostics mode, after the measurement values are complete,
            // and can never fail the capture.
            if (CameraDiagnostics.Enabled)
            {
                try
                {
                    mImageDataModel.Diagnostics = GatherDiagnostics(imageCharacteristics, imageCameraId, SensorBlackLevel);
                }
                catch
                {
                }
            }

            ImageCaptureEventArgs capArgs = new ImageCaptureEventArgs()
            {
                ImageData = mImageDataModel
            };

            mCaptureInProgress = false;
            ImageCaptureCompletedEvent?.Invoke(this, capArgs);
        }

        // Reads the camera values shown in diagnostics mode. None of them is used in a calculation.
        // Each value is read on its own; one that the phone does not provide is shown as "not reported".
        CaptureDiagnostics GatherDiagnostics(CameraCharacteristics c, string cameraUsed, BlackLevelPattern blackLevel)
        {
            CaptureDiagnostics d = new();
            TotalCaptureResult r = mTotalCaptureResult;

            d.Add("Camera opened", () => mCameraId);
            d.Add("Camera used", () => cameraUsed);
            d.Add("Lenses behind opened camera", () => OperatingSystem.IsAndroidVersionAtLeast(28) ? string.Join(" ", mCharacteristics.PhysicalCameraIds) : null);
            d.Add("Hardware level", () => Describe(c.Get(CameraCharacteristics.InfoSupportedHardwareLevel), "limited", "full", "legacy", "level 3", "external"));
            d.Add("Bayer pattern", () => mImageDataModel.BayerFilterPattern.ToString());
            d.Add("Raw size", () => $"{mImageDataModel.ImageWidth} x {mImageDataModel.ImageHeight}");
            d.Add("Row length (bytes)", () => mImageDataModel.RowStride);
            d.Add("Pixel array size", () => c.Get(CameraCharacteristics.SensorInfoPixelArraySize));
            d.Add("Active area", () => c.Get(CameraCharacteristics.SensorInfoActiveArraySize));
            d.Add("Active area, raw", () => c.Get(CameraCharacteristics.SensorInfoPreCorrectionActiveArraySize));
            d.Add("Raw margin", () =>
            {
                // The color pattern is defined from the top-left of the raw active area. If the raw image is
                // larger than that area and the area starts at an odd row or column, the colors are read
                // from the wrong positions.
                var area = (global::Android.Graphics.Rect)c.Get(CameraCharacteristics.SensorInfoPreCorrectionActiveArraySize);
                if (area == null)
                {
                    return null;
                }
                if (mImageDataModel.ImageWidth == area.Width() && mImageDataModel.ImageHeight == area.Height())
                {
                    return "none (the raw image is the active area)";
                }
                bool odd = area.Left % 2 != 0 || area.Top % 2 != 0;
                return $"active area starts at {area.Left}, {area.Top}: " +
                       (odd ? "ODD offset, colors may be read from the wrong positions" : "even offset, colors not affected");
            });
            d.Add("Sensor pixel mode", () => OperatingSystem.IsAndroidVersionAtLeast(31) ? Describe(r.Get(CaptureResult.SensorPixelMode), "default", "maximum resolution") : null);
            d.Add("Black level, fixed", () => $"{blackLevel.GetOffsetForIndex(0, 0)} {blackLevel.GetOffsetForIndex(1, 0)} {blackLevel.GetOffsetForIndex(0, 1)} {blackLevel.GetOffsetForIndex(1, 1)}");
            d.Add("Black level, this capture", () => ReadArray<float>(r.Get(CaptureResult.SensorDynamicBlackLevel)));
            d.Add("Optical black regions", () => c.Get(CameraCharacteristics.SensorOpticalBlackRegions));
            d.Add("White level, fixed", () => c.Get(CameraCharacteristics.SensorInfoWhiteLevel));
            d.Add("White level, this capture", () => r.Get(CaptureResult.SensorDynamicWhiteLevel));
            d.Add("ISO range", () => c.Get(CameraCharacteristics.SensorInfoSensitivityRange));
            d.Add("Highest analog ISO", () => c.Get(CameraCharacteristics.SensorMaxAnalogSensitivity));
            d.Add("Post-raw boost", () => r.Get(CaptureResult.ControlPostRawSensitivityBoost));
            d.Add("Exposure time range (ns)", () => c.Get(CameraCharacteristics.SensorInfoExposureTimeRange));
            d.Add("Auto-exposure state", () => Describe(r.Get(CaptureResult.ControlAeState), "inactive", "searching", "converged", "locked", "flash required", "precapture"));
            d.Add("Exposure compensation", () => r.Get(CaptureResult.ControlAeExposureCompensation));
            d.Add("Exposure metering regions allowed", () => c.Get(CameraCharacteristics.ControlMaxRegionsAe));
            d.Add("Preview metering region", () => mPreviewMeteringRegion);
            d.Add("Preview auto-exposure state", () => mPreviewExposureState);
            d.Add("Preview ISO", () => mPreviewIso > 0 ? mPreviewIso.ToString() : null);
            d.Add("Preview exposure time (ns)", () => mPreviewExposureNanoseconds > 0 ? mPreviewExposureNanoseconds.ToString() : null);
            d.Add("Aperture (f-number)", () => r.Get(CaptureResult.LensAperture));
            d.Add("Available apertures", () => ReadArray<float>(c.Get(CameraCharacteristics.LensInfoAvailableApertures)));
            d.Add("Lens filter density", () => r.Get(CaptureResult.LensFilterDensity));
            d.Add("Focal length (mm)", () => r.Get(CaptureResult.LensFocalLength));
            d.Add("Focus distance (1/m)", () => r.Get(CaptureResult.LensFocusDistance));
            d.Add("Autofocus mode", () => Describe(r.Get(CaptureResult.ControlAfMode), "off", "auto", "macro", "continuous video", "continuous picture", "extended depth of field"));
            d.Add("Lens state", () => Describe(r.Get(CaptureResult.LensState), "stationary", "moving"));
            d.Add("Focus distance calibration",() => Describe(c.Get(CameraCharacteristics.LensInfoFocusDistanceCalibration), "uncalibrated", "approximate", "calibrated"));
            d.Add("Zoom ratio", () => OperatingSystem.IsAndroidVersionAtLeast(30) ? r.Get(CaptureResult.ControlZoomRatio) : null);
            d.Add("Lens shading applied to raw", () => c.Get(CameraCharacteristics.SensorInfoLensShadingApplied));
            d.Add("Hot pixel mode", () => Describe(r.Get(CaptureResult.HotPixelMode), "off", "fast", "high quality"));
            d.Add("Noise reduction mode", () => Describe(r.Get(CaptureResult.NoiseReductionMode), "off", "fast", "high quality", "minimal", "zero shutter lag"));
            // noise profile: one (S, O) pair per colour position
            d.Add("Noise profile", () => string.Join(" ", ReadArray<global::Android.Util.Pair>(r.Get(CaptureResult.SensorNoiseProfile)).Select(p => $"({((double)p.First).ToString("G4", System.Globalization.CultureInfo.InvariantCulture)}, {((double)p.Second).ToString("G4", System.Globalization.CultureInfo.InvariantCulture)})")));

            try
            {
                d.WhiteLevel = (int)c.Get(CameraCharacteristics.SensorInfoWhiteLevel);
            }
            catch
            {
            }

            return d;
        }

        // Reads a Java array into a managed one. The Java array's wrapper is kept alive until the copy is finished:
        // without that, a garbage collection during the copy can release the Java array while it is still being
        // read, which crashes the app (seen 2026-12-22 in the "Noise profile" line during the sensitivity test).
        static T[] ReadArray<T>(Java.Lang.Object javaArray)
        {
            if (javaArray == null)
            {
                return null;
            }
            T[] result = javaArray.ToArray<T>();
            System.GC.KeepAlive(javaArray);
            return result;
        }

        // Shows a camera code with its meaning, for example "2 (converged)"
        static string Describe(Java.Lang.Object code, params string[] meanings)
        {
            if (code == null)
            {
                return null;
            }
            int value = (int)code;
            return value >= 0 && value < meanings.Length ? $"{value} ({meanings[value]})" : value.ToString();
        }

        // Tells the page that the capture in progress has failed (ImageData is null).
        // Does nothing if no capture is in progress, so a failure is reported only once.
        void ReportCaptureFailed(string message)
        {
            if (!mCaptureInProgress)
            {
                return;
            }
            mCaptureInProgress = false;

            ImageCaptureCompletedEvent?.Invoke(this, new ImageCaptureEventArgs()
            {
                ImageData = null,
                ErrorMessage = message
            });
        }

        public void SetTextureView(AutoFitTextureView textureView)
        {
            mTextureView = textureView;
            mPreviewSize = ConfigureTextureViewSize(GetRearFacingCameraCharacteristics());
        }

        // Sets the preview surface back to the camera picture size
        public void ApplyPreviewBufferSize()
        {
            try
            {
                if (mPreviewSize != null && mPreviewSize.Width > 0 && mPreviewSize.Height > 0)
                {
                    mTextureView?.SurfaceTexture?.SetDefaultBufferSize(mPreviewSize.Width, mPreviewSize.Height);
                }
            }
            catch
            {
            }
        }

        public AutoFitTextureView GetTextureView()
        {
            return mTextureView;
        }

        Size ConfigureTextureViewSize(CameraCharacteristics cameraCharacteristics)
        {
            if (cameraCharacteristics == null)
            {
                return new Size(0, 0);
            }

            var map = (StreamConfigurationMap)cameraCharacteristics.Get(CameraCharacteristics.ScalerStreamConfigurationMap);

            // For still image captures, we always use the largest available size.
            Size largestJpeg = (Size)Collections.Max(Arrays.AsList(map.GetOutputSizes((int)ImageFormatType.Jpeg)),
                                   new CompareSizesByArea());

            // Swap the view dimensions as needed if they are rotated relative to
            // the sensor.
            int sensorOrientation = (int)cameraCharacteristics.Get(CameraCharacteristics.SensorOrientation);
            bool swappedDimensions = sensorOrientation == 90 || sensorOrientation == 270;
            int rotatedViewWidth = mTextureView.Width;
            int rotatedViewHeight = mTextureView.Height;
            if (swappedDimensions)
            {
                rotatedViewWidth = mTextureView.Height;
                rotatedViewHeight = mTextureView.Width;
            }


            // Find the best preview size for these view dimensions and configured JPEG size.
            Size previewSize = ChooseOptimalSize(map.GetOutputSizes(Class.FromType(typeof(SurfaceTexture))),
                                   rotatedViewWidth, rotatedViewHeight, largestJpeg);

            if (swappedDimensions)
            {
                mTextureView.SetAspectRatio(
                    previewSize.Height, previewSize.Width);
            }
            else
            {
                mTextureView.SetAspectRatio(
                    previewSize.Width, previewSize.Height);
            }

            // height and width of the buffer needs to match the image height and width, not the 
            // texture view. So the dimensions are not swapped.
            mTextureView.SurfaceTexture.SetDefaultBufferSize(previewSize.Width, previewSize.Height);

            return previewSize;

        }

        Size ChooseOptimalSize(Size[] choices, int width, int height, Size aspectRatio)
        {
            // The preview does not need the camera's full resolution, so sizes above this are not used
            const int maxPreviewWidth = 1920;
            const int maxPreviewHeight = 1440;

            // Sizes with the wanted shape. A small tolerance is allowed because the largest picture
            // (for example 4080 x 3072) is often not exactly the same shape as the smaller 4:3 sizes.
            double wantedRatio = (double)aspectRatio.Width / aspectRatio.Height;
            List<Size> sameShape = new List<Size>();
            List<Size> bigEnough = new List<Size>();
            foreach (Size option in choices)
            {
                double ratio = (double)option.Width / option.Height;
                if (System.Math.Abs(ratio - wantedRatio) > 0.02 * wantedRatio ||
                    option.Width > maxPreviewWidth || option.Height > maxPreviewHeight)
                {
                    continue;
                }

                sameShape.Add(option);
                if (option.Width >= width && option.Height >= height)
                {
                    bigEnough.Add(option);
                }
            }

            if (bigEnough.Count > 0)
            {
                // the smallest size that still fills the view
                return (Size)Collections.Min(bigEnough, new CompareSizesByArea());
            }
            if (sameShape.Count > 0)
            {
                // none fills the view: the largest one with the right shape
                return (Size)Collections.Max(sameShape, new CompareSizesByArea());
            }

            // None found
            return choices[0];
        }



        void StartBackgroundThread()
        {
            mBackgroundThread = new HandlerThread("CameraBackground");
            mBackgroundThread.Start();
            lock (mCameraStateLock)
            {
                mBackgroundHandler = new Handler(mBackgroundThread.Looper);
            }
        }
        void StopBackgroundThread()
        {
            HandlerThread thread;
            lock (mCameraStateLock)
            {
                thread = mBackgroundThread;
                mBackgroundThread = null;
                mBackgroundHandler = null;
            }

            if (thread == null)
            {
                return; // already stopped
            }

            try
            {
                thread.QuitSafely();

                // CloseCamera can be called from a camera callback (disconnected, error, configure failed),
                // which runs on this background thread. A thread cannot wait for itself to finish, so only
                // wait when called from another thread, and never wait indefinitely.
                bool calledFromBackgroundThread = Java.Lang.Thread.CurrentThread().Equals(thread);
                if (!calledFromBackgroundThread)
                {
                    thread.Join(2000);
                }
            }
            catch
            {
            }
        }
        public void CloseCamera()
        {
            IsOpen = false;
            lock (mCameraStateLock)
            {
                // Close the session, the camera and the image readers, and release the preview surface, so their
                // large native image buffers are freed now rather than whenever the garbage collector runs.
                // A new set is created each time the camera opens (each visit to the capture page, each return to the app).
                try { mCaptureSession?.Close(); } catch { }
                mCaptureSession = null;

                if (mCameraDevice != null)
                {
                    try { mCameraDevice.Close(); } catch { }
                    mCameraDevice = null;
                }

                try { mRawImageReader?.Close(); } catch { }
                mRawImageReader = null;
                try { mJpegImageReader?.Close(); } catch { }
                mJpegImageReader = null;

                try { mOutputSurface?.Release(); } catch { }
                mOutputSurface = null;
            }
            StopBackgroundThread();
        }
    }

    class CompareSizesByArea : Java.Lang.Object, IComparator
    {
        public int Compare(Size lhs, Size rhs)
        {
            // We cast here to ensure the multiplications won't overflow
            return Long.Signum((long)lhs.Width * lhs.Height -
            (long)rhs.Width * rhs.Height);
        }

        // This is the method Java calls (for example from Collections.Max and Collections.Min)
        int IComparator.Compare(Java.Lang.Object lhs, Java.Lang.Object rhs)
        {
            return Compare(global::Android.Runtime.Extensions.JavaCast<Size>(lhs), global::Android.Runtime.Extensions.JavaCast<Size>(rhs));
        }

        bool IComparator.Equals(Java.Lang.Object @object)
        {
            return false;
        }
    }
}
