using FinanceManager.Web.Services.Pictures;
using Microsoft.AspNetCore.Components;

namespace FinanceManager.Web.Components.Pictures;

/// <summary>Shows pictures, and new ones as they are drawn.</summary>
public abstract class PictureComponent : ComponentBase, IDisposable
{
    [Inject] protected PictureService Pictures { get; set; } = null!;

    protected PictureBook Book => Pictures.Book;

    protected override void OnInitialized() => Pictures.Changed += OnChanged;

    private void OnChanged() => _ = InvokeAsync(StateHasChanged);

    public void Dispose()
    {
        Pictures.Changed -= OnChanged;
        GC.SuppressFinalize(this);
    }
}
