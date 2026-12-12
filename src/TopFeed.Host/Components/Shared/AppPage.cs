using System.Net;
using TopFeed.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace TopFeed.Host.Components.Shared;

/// <summary>Base for admin UI pages: current user, admin check, toasts, confirmations and admin-guarded actions.</summary>
public abstract class AppPage : ComponentBase
{
    [CascadingParameter] private Task<AuthenticationState>? AuthState { get; set; }
    [Inject] private IAuthorizationService Authz { get; set; } = default!;
    [Inject] protected INotificationService Toasts { get; set; } = default!;
    [Inject] protected IDialogService Dialogs { get; set; } = default!;
    [Inject] protected IServiceProvider Services { get; set; } = default!;
    [Inject] protected ILogger<AppPage> Log { get; set; } = default!;
    [Inject] private IConfiguration Config { get; set; } = default!;

    /// <summary>Minutes between scheduled sync runs (Scheduler:IntervalMinutes).</summary>
    protected int SchedulerMinutes => Math.Max(1, Config.GetValue("Scheduler:IntervalMinutes", 15));

    protected bool IsAdmin { get; private set; }
    protected string UserName { get; private set; } = "unknown";
    protected bool Busy { get; set; }

    /// <summary>True after the first <see cref="LoadAsync"/> finished (used to switch from skeletons to content).</summary>
    protected bool Loaded { get; private set; }

    protected override async Task OnInitializedAsync()
    {
        if (AuthState is not null)
        {
            var state = await AuthState;
            UserName = state.User.Identity?.Name ?? "unknown";
            IsAdmin = (await Authz.AuthorizeAsync(state.User, Policies.Admin)).Succeeded;
        }
        try
        {
            await LoadAsync();
        }
        finally
        {
            Loaded = true;
        }
    }

    protected virtual Task LoadAsync() => Task.CompletedTask;

    /// <summary>Creates a service that is not registered in DI (UI-only services in Infrastructure/Sync).</summary>
    protected T Create<T>() where T : class => Services.GetService<T>() ?? ActivatorUtilities.CreateInstance<T>(Services);

    /// <summary>Runs an admin action: refuses for viewers, shows errors as toast, toggles <see cref="Busy"/>.</summary>
    protected async Task AdminAsync(Func<Task> action, string? success = null)
    {
        if (Busy) return;
        if (AuthState is not null)
        {
            var state = await AuthState;
            IsAdmin = (await Authz.AuthorizeAsync(state.User, Policies.Admin)).Succeeded;
        }
        if (!IsAdmin)
        {
            await ToastError("You need the Admin role to change this.");
            return;
        }
        Busy = true;
        StateHasChanged();
        try
        {
            await action();
            if (success is not null) await ToastSuccess(success);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Admin action failed");
            await ToastError(ex.Message);
        }
        finally
        {
            Busy = false;
        }
    }

    protected Task Report(bool ok, string message) => ok ? ToastSuccess(message) : ToastError(message);

    protected Task ToastSuccess(string message) => Toasts.ShowSuccessToastAsync(message, lifetime: 5);
    protected Task ToastError(string message) => Toasts.ShowErrorToastAsync(message, lifetime: 10);
    protected Task ToastWarning(string message) => Toasts.ShowWarningToastAsync(message, lifetime: 8);
    protected Task ToastInfo(string message) => Toasts.ShowInfoToastAsync(message, lifetime: 4);

    /// <summary>Shows a confirmation dialog. <paramref name="message"/> is plain text (HTML-encoded here).</summary>
    protected async Task<bool> ConfirmAsync(string title, string message, string confirm = "Confirm", bool destructive = false)
    {
        var result = await Dialogs.ShowMessageBoxAsync(new MessageBoxOptions
        {
            Title = WebUtility.HtmlEncode(title),
            Message = WebUtility.HtmlEncode(message),
            PrimaryButton = confirm,
            SecondaryButton = "Cancel",
            PrimaryShortCut = null,
            SecondaryShortCut = "Escape",
            Icon = destructive ? new Icons.Filled.Size20.Warning() : new Icons.Regular.Size20.QuestionCircle(),
            IconColor = destructive ? Color.Warning : Color.Default,
        });
        return !result.Cancelled;
    }
}
