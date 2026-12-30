using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// The account's password, typed on the on-screen keyboard beside who's signing in and where: a
/// saved profile, or one being added.
/// MENU or Enter signs in; B goes back to the profiles.
/// </summary>
public partial class BigScreenPasswordViewModel : BigScreenPageViewModel
{
    private readonly BigScreenSignInViewModel _signIn;

    public BigScreenPasswordViewModel(BigScreenShellViewModel shell, BigScreenSignInViewModel signIn) : base(shell)
    {
        _signIn = signIn;

        Keyboard = new BigScreenKeyboard(shell) { IsMasked = true };
        Keyboard.Submitted += (_, _) => SignInCommand.Execute(null);
        Keyboard.CloseRequested += (_, _) => Shell.GoBack();
        Keyboard.HintsChanged += (_, _) => UpdateHints();

        UpdateHints();
    }

    public LoginViewModel Login => _signIn.Login;

    public BigScreenKeyboard Keyboard { get; }

    public string StaySignedInLabel => Localize(Strings.BigScreen.SignIn.StaySignedInOnDevice);

    [ObservableProperty]
    private string? _error;

    public bool HasError => !string.IsNullOrEmpty(Error);

    partial void OnErrorChanged(string? value) => OnPropertyChanged(nameof(HasError));

    [ObservableProperty]
    private bool _isSigningIn;

    public bool IsPasswordRevealed => !Keyboard.IsMasked;

    public string RevealLabel => Localize(IsPasswordRevealed
        ? Strings.Authentication.Profiles.HidePassword
        : Strings.Authentication.Profiles.ShowPassword);

    [RelayCommand]
    private void ToggleReveal()
    {
        Keyboard.IsMasked = !Keyboard.IsMasked;
        OnPropertyChanged(nameof(IsPasswordRevealed));
        OnPropertyChanged(nameof(RevealLabel));
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsSigningIn || string.IsNullOrEmpty(Keyboard.Text))
            return;

        IsSigningIn = true;
        Error = null;

        try
        {
            Login.Password = Keyboard.Text;
            await Login.LoginCommand.ExecuteAsync(null);

            if (Login.HasError)
            {
                Error = Login.StatusMessage;
                Keyboard.Text = string.Empty;
            }
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    private void UpdateHints() =>
        Hints.ReplaceWith(Keyboard.Hints(BackHint(), Localize(Strings.Authentication.Login.SignIn)).ToList());

    public override void OnHidden()
    {
        // The password never outlives the page
        if (!Login.IsLoading)
            Login.Password = string.Empty;
    }
}
