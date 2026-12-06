using FamilyLists.App.Services;

namespace FamilyLists.App.Views;

/// <summary>After the hand-over: Family Lists has moved into the new app. Nothing syncs here any more.</summary>
public sealed class MovedPage : ContentPage
{
    public MovedPage()
    {
        Shell.SetNavBarIsVisible(this, false);
        var open = new Button { Text = "Open the new app" };
        open.Clicked += (_, _) => NewApp.Open();
        var uninstall = new Button { Text = "Uninstall Family Lists" };
        uninstall.Clicked += (_, _) => NewApp.UninstallMe();
        Content = new VerticalStackLayout
        {
            Padding = new Thickness(24, 64),
            Spacing = 16,
            Children =
            {
                new Label { Text = "Family Lists has moved", FontSize = 26, FontFamily = "OpenSansSemibold" },
                new Label
                {
                    Text = "Everything is in the new app now, and it keeps your family in sync. Family Lists no longer syncs on this phone, "
                        + "so changes made here wouldn't reach anyone. You can uninstall it.",
                    FontSize = 17,
                },
                open,
                uninstall,
            },
        };
    }
}
