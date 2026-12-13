using HydroColor.ViewModels;

namespace HydroColor.Views;

public partial class WelcomeView : ContentPage
{
    readonly WelcomeViewModel _viewModel;

	public WelcomeView(WelcomeViewModel welcomeViewModel)
	{
		InitializeComponent();
        _viewModel = welcomeViewModel;
        BindingContext = welcomeViewModel;

        // Next and Back change the view model's position; slide the carousel to it
        _viewModel.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(WelcomeViewModel.CarouselPosition))
            {
                WelcomeCarousel.ScrollTo(_viewModel.CarouselPosition, position: ScrollToPosition.Center, animate: true);
            }
        };
    }

    // CarouselView can jump back to the first page by itself after a re-layout (returning from the
    // browser or from the background). Put it back on the view model's page, without animation,
    // but not while a slide started by Next or Back is still running.
    void WelcomeCarousel_PositionChanged(object sender, PositionChangedEventArgs e)
    {
        if (!_viewModel.PageChangeInProgress && e.CurrentPosition != _viewModel.CarouselPosition)
        {
            Dispatcher.Dispatch(() => WelcomeCarousel.ScrollTo(_viewModel.CarouselPosition, position: ScrollToPosition.Center, animate: false));
        }
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (WelcomeCarousel.Position != _viewModel.CarouselPosition)
        {
            WelcomeCarousel.ScrollTo(_viewModel.CarouselPosition, position: ScrollToPosition.Center, animate: false);
        }
    }

    protected override bool OnBackButtonPressed()
    {
        // Opened again from the About page: back on the first page leaves the intro
        if (_viewModel.CarouselPosition == 0 && Navigation.NavigationStack.Count > 1)
        {
            return base.OnBackButtonPressed();
        }
        _viewModel.BackButtonClick();
        return true;
    }

}
