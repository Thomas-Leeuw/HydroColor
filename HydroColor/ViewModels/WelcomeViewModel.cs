using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HydroColor.Models;
using HydroColor.Resources.Strings;
using System.Collections.ObjectModel;

namespace HydroColor.ViewModels
{
    public partial class WelcomeViewModel : ObservableObject
    {

        [ObservableProperty]
        int carouselPosition;

        [ObservableProperty]
        ObservableCollection<WelcomePageModel> welcomePages;

        [ObservableProperty]
        bool backButtonVisible;

        [ObservableProperty]
        string nextButtonText;

        [ObservableProperty]
        bool hideWelcomeScreenChecked;

        public WelcomeViewModel()
        {

            WelcomePages = new ObservableCollection<WelcomePageModel>
            {
                new()
                {
                    IntroTitle = Strings.Welcome_WelcomeToHydroColorTitle,
                    IntroBody = Strings.Welcome_WelcomeToHydroColorBody,
                    IntroImage = "appicon_image.png"
                },
                new()
                {
                    IntroTitle = Strings.Welcome_WhatsNeededTitle,
                    IntroBody = Strings.Welcome_WhatsNeededBody,
                    IntroImage = "graycard.png"
                },
                new()
                {
                    IntroTitle = Strings.Welcome_CollectingImagesTitle,
                    IntroBody = Strings.Welcome_CollectingImagesBody,
                    IntroImage = "image_set.png"
                },
                new()
                {
                    IntroTitle = Strings.Welcome_ImageAnglesTitle,
                    IntroBody = Strings.Welcome_ImageAnglesBody,
                    IntroImage = "image_angle_guides.png"
                },
                new()
                {
                    IntroTitle = Strings.Welcome_LearnMoreTitle,
                    IntroBody = Strings.Welcome_LearnMoreBody,
                    IntroImage = "learn_more.png",
                    ShowLearnMoreLinks = true
                }
            };

            HideWelcomeScreenChecked = Preferences.Default.Get(PreferenceKeys.HideWelcomeScreen, false);

            OnCarouselPositionChanged(CarouselPosition);
        }

        // A tap within this time of the previous page change is ignored, so a new change never starts
        // while the slide animation of the last one is still running
        static readonly TimeSpan PageChangeLockout = TimeSpan.FromMilliseconds(400);
        DateTime _lastPageChange = DateTime.MinValue;
        bool _leaving;

        // True while the slide animation of the last page change may still be running
        public bool PageChangeInProgress => DateTime.UtcNow - _lastPageChange < PageChangeLockout;

        bool TryStartPageChange()
        {
            if (DateTime.UtcNow - _lastPageChange < PageChangeLockout)
            {
                return false;
            }
            _lastPageChange = DateTime.UtcNow;
            return true;
        }

        [RelayCommand]
        async Task NextButtonClick()
        {
            if (CarouselPosition + 1 < WelcomePages.Count)
            {
                if (TryStartPageChange())
                {
                    CarouselPosition++;
                }
            }
            else if (!_leaving)
            {
                _leaving = true;   // ignore a second tap on Start
                Preferences.Default.Set(PreferenceKeys.HideWelcomeScreen, HideWelcomeScreenChecked);
                await Shell.Current.GoToAsync("//MainTabView");
            }
        }

        [RelayCommand]
        public void BackButtonClick()
        {
            if (CarouselPosition - 1 >= 0 && TryStartPageChange())
            {
                CarouselPosition--;
            }
        }

        // Buttons follow the view model's position (the view model, not the carousel, decides the page)
        partial void OnCarouselPositionChanged(int value)
        {
            BackButtonVisible = value != 0;
            NextButtonText = value == WelcomePages.Count - 1 ? Strings.Welcome_StartButton : Strings.Welcome_NextButton;
        }

        [RelayCommand]
        void LinkClicked(string url)
        {
            try
            {
                Uri uri = new Uri(url);
                Browser.Default.OpenAsync(uri, BrowserLaunchMode.SystemPreferred);
            }
            catch
            {

            }
        }

    }
}
