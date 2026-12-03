using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PadCraft.ReceiverApp;

internal sealed class Instance : IDisposable
{
    private const string WindowTag = "VosPad.Receiver.Window.37BC414C-150C-4F92-B444-85C4032AF4E7";
    private const string Prefix = @"Local\VosPad.Receiver.37BC414C-150C-4F92-B444-85C4032AF4E7.";
    private const int Show = 5;
    private const int Restore = 9;
    private readonly Mutex mutex;

    private Instance(Mutex mutex) => this.mutex = mutex;

    internal static Instance? Enter(string key)
    {
        Mutex mutex;
        try { mutex = new Mutex(false, Prefix + key); }
        catch (UnauthorizedAccessException)
        {
            // A shortcut can run with fewer privileges than the existing receiver.
            return null;
        }

        try
        {
            if (mutex.WaitOne(0)) return new Instance(mutex);
        }
        catch (AbandonedMutexException)
        {
            return new Instance(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }

        mutex.Dispose();
        return null;
    }

    public void Dispose()
    {
        mutex.ReleaseMutex();
        mutex.Dispose();
    }

    internal static void Mark(nint window)
    {
        if (SetProp(window, WindowTag, 1) == 0)
            Debug.WriteLine("VosPad could not mark the receiver window for reactivation.");
    }

    internal static void Unmark(nint window) => RemoveProp(window, WindowTag);

    internal static void Focus()
    {
        EnumWindows(static (window, _) =>
        {
            if (GetProp(window, WindowTag) != 1) return 1;
            if (IsIconic(window) != 0) ShowWindowAsync(window, Restore);
            else if (IsWindowVisible(window) == 0) ShowWindowAsync(window, Show);
            SetForegroundWindow(window);
            return 0;
        }, 0);
    }

    private delegate int EnumWindow(nint window, nint state);

    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetProp(nint window, string name, nint value);

    [DllImport("user32.dll", EntryPoint = "GetPropW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetProp(nint window, string name);

    [DllImport("user32.dll", EntryPoint = "RemovePropW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemoveProp(nint window, string name);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int EnumWindows(EnumWindow callback, nint state);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int IsIconic(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int IsWindowVisible(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ShowWindowAsync(nint window, int command);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetForegroundWindow(nint window);
}
