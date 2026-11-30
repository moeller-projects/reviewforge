using Bunit;
using Microsoft.JSInterop;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public class NativeHelpDialogTests
{
    [Fact]
    public async Task Help_has_stable_command_target_and_notifies_owner_only_once()
    {
        await using var context = new BunitContext();
        var module = context.JSInterop.SetupModule("./dashboard-dialog.js");
        module.SetupVoid("open", _ => true).SetVoidResult();
        module.SetupVoid("close", _ => true).SetVoidResult();
        var dismissed = 0;
        var dialog = context.Render<WorkbenchDialog>(p => p.Add(x => x.Id, "help")
            .Add(x => x.OnDismiss, () => dismissed++)
            .AddChildContent("<button type=\"button\" commandfor=\"help\" command=\"close\" autofocus>Close help</button>"));
        Assert.Equal("help", dialog.Find("dialog").Id);
        Assert.IsType<DotNetObjectReference<WorkbenchDialog>>(module.Invocations["open"].Single().Arguments[2]);
        await dialog.InvokeAsync(dialog.Instance.OnNativeClose);
        await dialog.InvokeAsync(dialog.Instance.OnNativeClose);
        Assert.Equal(1, dismissed);
        var instance = dialog.Instance;
        await context.DisposeComponentsAsync();
        await instance.OnNativeClose();
        Assert.Equal(1, dismissed);
    }

    [Fact]
    public async Task Guarded_dialog_does_not_enable_native_dismissal()
    {
        await using var context = new BunitContext();
        var module = context.JSInterop.SetupModule("./dashboard-dialog.js");
        module.SetupVoid("open", _ => true).SetVoidResult();
        module.SetupVoid("close", _ => true).SetVoidResult();
        var dialog = context.Render<WorkbenchDialog>();
        Assert.Null(module.Invocations["open"].Single().Arguments[2]);
        await dialog.InvokeAsync(dialog.Instance.OnNativeClose);
    }
}
