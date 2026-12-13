using PassDpi.Core;
using PassDpi.Engine;
using PassDpi.Engine.Spoof;
using PassDpi.Engine.Zapret;

namespace PassDpi.Service;

/// <summary>Picks the DPI bypass engine for this operating system.</summary>
public static class EngineFactory
{
    public static IEngine ForThisSystem(string engineDir, ILog log)
    {
        if (OperatingSystem.IsWindows()) return new GoodbyeDpiEngine(engineDir, log);
        if (OperatingSystem.IsLinux()) return new ZapretEngine(engineDir, log);
        if (OperatingSystem.IsMacOS()) return new SpoofDpiEngine(engineDir, log);
        throw new PlatformNotSupportedException("PassDPI has no engine for this operating system yet.");
    }
}
