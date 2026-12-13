<p align="center">
  <img src="HydroColor/Resources/Images/appicon_image.png" width="120" alt="HydroColor app icon">
</p>

# HydroColor: A Water Quality App

HydroColor is a smartphone app that measures the reflectance (the color) of natural water bodies using the phone's camera. From three photos (a gray card, the sky and the water) it computes remote sensing reflectance in the camera's red, green and blue channels, and derives water turbidity, suspended particulate matter (SPM) and particulate backscatter from the red channel.

HydroColor was developed by Thomas Leeuw and Emmanuel Boss at the University of Maine. Since the 2018 publication below, the app has been improved to use RAW camera data.

Download: [App Store (iPhone)](https://apps.apple.com/us/app/hydrocolor-water-quality-app/id816427169) · [Google Play (Android)](https://play.google.com/store/apps/details?id=com.h2optics.hydrocolor)

For more information on how HydroColor works, see the following links:

[Simple Overview](https://misclab.umeoce.maine.edu/research/HydroColor.php)

[Leeuw, T.; Boss, E. The HydroColor App: Above Water Measurements of Remote Sensing Reflectance and Turbidity Using a Smartphone Camera. Sensors 2018, 18, 256.](https://www.mdpi.com/1424-8220/18/1/256)

<p align="center">
  <img src="HydroColor/Resources/Images/learn_more.png" width="400" alt="learn_more">
</p>

## What Language is HydroColor Written In?
HydroColor is written in C# and uses the .NET MAUI framework. This framework allows the app to work across both Apple iOS and Android devices.

The same codebase is shared between the iOS and Android versions of the app, with the exception of the camera control. Platform specific code was required for controlling the camera on each platform.

The HydroColor code can be compiled and run using Visual Studio. The Community version of Visual Studio is free for individual developers.

## Where Is the Code That Calculates the Optical Products?

- [`HydroColor/Services/OpticalPropertiesCalculator.cs`](HydroColor/Services/OpticalPropertiesCalculator.cs): reflectance, turbidity, SPM and backscatter
- [`HydroColor/Services/BayerPatternDemosaic.cs`](HydroColor/Services/BayerPatternDemosaic.cs): reduces each RAW image to one value per color channel
- [`HydroColor/Platforms/Android/CameraController.cs`](HydroColor/Platforms/Android/CameraController.cs) and [`HydroColor/Platforms/iOS/CameraController.cs`](HydroColor/Platforms/iOS/CameraController.cs): RAW capture, exposure, sensitivity and black level on each platform

## Citation

If you use HydroColor in your work, please cite:

Leeuw, T.; Boss, E. The HydroColor App: Above Water Measurements of Remote Sensing Reflectance and Turbidity Using a Smartphone Camera. *Sensors* 2018, 18, 256. https://doi.org/10.3390/s18010256

## License
This code is released under the GNU GPLv3 license. See the [LICENSE](LICENSE) file for more information.
