using APZZ.Core.Mvvm;

namespace APZZ.Desktop.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
    private bool _isBusy;
    private string _statusMessage = string.Empty;

    public abstract string PageTitle { get; }
    public abstract string PageSubtitle { get; }

    public bool IsBusy
    {
        get => _isBusy;
        protected set => SetProperty(ref _isBusy, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        protected set => SetProperty(ref _statusMessage, value);
    }

    public virtual Task OnNavigatedToAsync() => Task.CompletedTask;
}
