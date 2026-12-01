using System.ComponentModel;
using System.Windows.Controls;
using ReadyKvm.App.ViewModels;

namespace ReadyKvm.App.Views;

public partial class AutoDisableView : UserControl
{
    public AutoDisableView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged old)
            {
                old.PropertyChanged -= OnChanged;
            }

            if (e.NewValue is INotifyPropertyChanged vm)
            {
                vm.PropertyChanged += OnChanged;
            }

            UpdateBanner();
        };
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => UpdateBanner();

    private void UpdateBanner()
    {
        var paused = (DataContext as AutoDisableViewModel)?.IsPausedNow == true;
        BannerIcon.SetResourceReference(Border.BackgroundProperty, paused ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush");
        BannerGlyph.Text = paused ? "" : "";
    }
}
