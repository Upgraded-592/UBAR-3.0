UBAR native WinUI flyout patch

Replace these files in the UbarFlyout project:
- MainWindow.xaml.cs
- MainPage.xaml
- MainPage.xaml.cs

This changes the visible surface from a manually positioned 360x240 top-level window to a WinUI Flyout attached to a 1x1 anchor host. The named-pipe protocol and MainWindow.ShowFlyout(...) method signature are preserved.

Important limitations / test notes:
- The flyout content is a placeholder; replace it with the actual module content.
- The requested screen coordinates position the anchor host, and WinUI chooses the flyout's final placement around that anchor. It may flip/adjust placement near screen edges.
- This patch has not been compiled against the user's local project because the full UbarFlyout project files were not provided in this conversation. Build and test before treating it as verified.
- Click-away dismissal is delegated to WinUI FlyoutBase. The patch listens for the flyout Closed event and hides the tiny anchor host after outside-click dismissal or an explicit hide command.
