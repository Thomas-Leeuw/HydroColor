using HydroColor.ViewModels;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Maps;

namespace HydroColor.Views;

public partial class CollectDataView : ContentPage
{
	public CollectDataView(CollectDataViewModel collectDataViewModel)
	{
		InitializeComponent();

#if ANDROID
        // Black status bar with white text. Android only: on iOS the status bar text is set app-wide
        // by UIStatusBarStyle in Info.plist, and this behavior cannot apply it there.
        Behaviors.Add(new CommunityToolkit.Maui.Behaviors.StatusBarBehavior
        {
            StatusBarColor = Colors.Black,
            StatusBarStyle = CommunityToolkit.Maui.Core.StatusBarStyle.LightContent
        });
#endif

        Action<MapSpan> MoveMapLocationAction = new Action<MapSpan>((span) => {
            UserLocationMap.MoveToRegion(span);
            });

        collectDataViewModel.MoveMapLocationAction = MoveMapLocationAction;
        BindingContext = collectDataViewModel;

    }

}