using Microsoft.Extensions.DependencyInjection;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public sealed class NativeViewRedrawTests
{
    [Fact]
    public void NoNativeViewRedraw_opts_out_and_does_no_work()
    {
        var redraw = new NoNativeViewRedraw();

        Assert.Null(redraw.ExpectedHandleDescriptor);
        redraw.RequestRedraw(IntPtr.Zero);
        redraw.RequestRedraw(new IntPtr(1));
    }

    [Fact]
    public void MacOS_registers_native_redraw_with_NSView_support()
    {
        var services = new ServiceCollection().AddMacOSPlatform();
        var registration = Assert.Single(services, d => d.ServiceType == typeof(INativeViewRedraw));
        Assert.Equal(typeof(MacNativeViewRedraw), registration.ImplementationType);

        using var provider = services.BuildServiceProvider();
        var redraw = Assert.IsType<MacNativeViewRedraw>(provider.GetRequiredService<INativeViewRedraw>());
        Assert.Equal("NSView", redraw.ExpectedHandleDescriptor);
    }

    [Fact]
    public void MacNativeViewRedraw_ignores_a_missing_handle()
    {
        new MacNativeViewRedraw().RequestRedraw(IntPtr.Zero);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Windows_and_Linux_register_the_concrete_noop_redraw_extension(bool windows)
    {
        var services = new ServiceCollection();
        if (windows) services.AddWindowsPlatform();
        else services.AddLinuxPlatform();

        var registration = Assert.Single(services, d => d.ServiceType == typeof(INativeViewRedraw));
        Assert.Equal(typeof(NoNativeViewRedraw), registration.ImplementationType);

        using var provider = services.BuildServiceProvider();
        var redraw = Assert.IsType<NoNativeViewRedraw>(provider.GetRequiredService<INativeViewRedraw>());
        Assert.Null(redraw.ExpectedHandleDescriptor);
        redraw.RequestRedraw(new IntPtr(1));
    }
}
