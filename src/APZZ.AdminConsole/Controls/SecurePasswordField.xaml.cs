using System.Windows;
using System.Windows.Controls;

namespace APZZ.AdminConsole.Controls;

public partial class SecurePasswordField : UserControl
{
    public static readonly DependencyProperty PasswordProperty = DependencyProperty.Register(
        nameof(Password),
        typeof(string),
        typeof(SecurePasswordField),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPasswordPropertyChanged));

    private bool _isSyncing;

    public SecurePasswordField()
    {
        InitializeComponent();
    }

    public string Password
    {
        get => (string)GetValue(PasswordProperty);
        set => SetValue(PasswordProperty, value);
    }

    private static void OnPasswordPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SecurePasswordField control || control._isSyncing) return;

        var incoming = e.NewValue as string ?? string.Empty;
        control._isSyncing = true;
        try
        {
            if (control.HiddenBox.Password != incoming)
            {
                control.HiddenBox.Password = incoming;
            }
            if (control.VisibleBox.Text != incoming)
            {
                control.VisibleBox.Text = incoming;
            }
        }
        finally
        {
            control._isSyncing = false;
        }
    }

    private void HiddenBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _isSyncing = true;
        try
        {
            var value = HiddenBox.Password;
            if (VisibleBox.Text != value) VisibleBox.Text = value;
            Password = value;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void VisibleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing) return;
        _isSyncing = true;
        try
        {
            var value = VisibleBox.Text;
            if (HiddenBox.Password != value) HiddenBox.Password = value;
            Password = value;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void RevealToggle_Changed(object sender, RoutedEventArgs e)
    {
        var show = RevealToggle.IsChecked == true;
        RevealToggle.Content = show ? "Hide" : "Show";
        VisibleBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        HiddenBox.Visibility = show ? Visibility.Collapsed : Visibility.Visible;

        if (show)
        {
            VisibleBox.Focus();
            VisibleBox.CaretIndex = VisibleBox.Text.Length;
        }
        else
        {
            HiddenBox.Focus();
        }
    }
}
