using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Shapes;
using ReadyKvm.App.ViewModels;

namespace ReadyKvm.App.Views;

public partial class SecurityView : UserControl
{
    public SecurityView()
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

            UpdateDot();
        };
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => UpdateDot();

    private void UpdateDot()
    {
        if (DataContext is not SecurityViewModel vm)
        {
            return;
        }

        var key = !vm.TrustedEnabled ? "SystemFillColorNeutralBrush"
            : vm.IsTrustedActive ? "SystemFillColorSuccessBrush"
            : "SystemFillColorCautionBrush";
        TrustDot.SetResourceReference(Shape.FillProperty, key);
    }
}
