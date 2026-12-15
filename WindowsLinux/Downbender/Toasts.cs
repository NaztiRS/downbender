using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Xml.Linq;
using Avalonia.Platform;
using Microsoft.Win32;

namespace Downbender;

/// <summary>
/// Windows notifications (toasts) for an unpackaged app, through the WinRT ABI directly: the app
/// targets plain net10.0, without the Windows SDK projection.
///
/// Identity: Velopack gives the installed app an AppUserModelID (velopack.NaztiRS.Downbender) for
/// the process and its Start menu and desktop shortcuts. Notifications use that ID; a portable or
/// development copy without one uses NaztiRS.Downbender. Either way the ID is also described under
/// HKCU\Software\Classes\AppUserModelId (name and icon), which is what Windows needs to show
/// notifications of an app without a shortcut.
///
/// Clicks: a notification opens a downbender:// link (protocol activation), which works without a
/// COM activator: Windows starts Downbender with the link, and that process hands it to the copy
/// already running (RunningCopy), or opens Downbender if it was closed.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsToasts : INotificationSink
{
    public const string FallbackId = "NaztiRS.Downbender";
    private const string Group = "downloads";
    private static readonly string Classes = @"Software\Classes\AppUserModelId\";

    private readonly string appId;
    private int count;

    private WindowsToasts(string appId) => this.appId = appId;

    public string AppId => appId;

    /// <summary>Null before Windows 10, or when the app's identity cannot be described.</summary>
    public static WindowsToasts? Create()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return null;
        try
        {
            string id = ExplicitAppId() ?? FallbackId;
            Describe(id);
            return new WindowsToasts(id);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Removes the description written by <see cref="Create"/> (uninstall).</summary>
    public static void Forget()
    {
        foreach (string? id in new[] { ExplicitAppId(), "velopack.NaztiRS.Downbender", FallbackId })
        {
            if (id == null) continue;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Classes + id);
                // Only the description this app wrote: its icon lives in Downbender's data folder.
                if (key?.GetValue("IconUri") is string icon && icon.StartsWith(RunningCopy.DataFolder, StringComparison.OrdinalIgnoreCase))
                    Registry.CurrentUser.DeleteSubKeyTree(Classes + id, throwOnMissingSubKey: false);
            }
            catch (Exception) { }
        }
    }

    private static string? ExplicitAppId()
    {
        try { return GetCurrentProcessExplicitAppUserModelID(out string? id) == 0 && !string.IsNullOrEmpty(id) ? id : null; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    // Name and icon for the notifications' header, without relying on a shortcut.
    private static void Describe(string id)
    {
        string icon = Path.Combine(RunningCopy.DataFolder, "notification-icon.png");
        // Rewritten when an update changed the app's icon.
        if (IconPng() is { } png && (!File.Exists(icon) || !File.ReadAllBytes(icon).AsSpan().SequenceEqual(png)))
        {
            Directory.CreateDirectory(RunningCopy.DataFolder);
            File.WriteAllBytes(icon, png);
        }
        using var key = Registry.CurrentUser.CreateSubKey(Classes + id);
        if (key.GetValue("DisplayName") as string != "Downbender") key.SetValue("DisplayName", "Downbender");
        if (File.Exists(icon) && key.GetValue("IconUri") as string != icon) key.SetValue("IconUri", icon);
    }

    // App.ico holds a single PNG image; Windows wants a .png or .ico file on disk.
    private static byte[]? IconPng()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Downbender/App.ico"));
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return ToastFormat.PngInIcon(buffer.ToArray());
    }

    public bool Show(ToastContent content)
    {
        using var manager = Factory("Windows.UI.Notifications.ToastNotificationManager", ManagerStatics);
        using var id = new HString(appId);
        Check(Call<GetWithString>(manager.Pointer, 7)(manager.Pointer, id.Handle, out var notifierPointer));
        using var notifier = new ComPointer(notifierPointer);
        // NotificationSetting.Enabled is 0; an unknown setting (the call can fail) still tries.
        if (Call<GetInt>(notifier.Pointer, 8)(notifier.Pointer, out int setting) == 0 && setting != 0) return false;

        using var className = new HString("Windows.Data.Xml.Dom.XmlDocument");
        Check(RoActivateInstance(className.Handle, out var documentPointer));
        using var document = new ComPointer(documentPointer);
        using (var io = document.As(XmlDocumentIO))
        using (var xml = new HString(ToastFormat.Xml(content)))
            Check(Call<PutString>(io.Pointer, 6)(io.Pointer, xml.Handle));

        using var factory = Factory("Windows.UI.Notifications.ToastNotification", NotificationFactory);
        using var xmlDocument = document.As(XmlDocument);
        Check(Call<GetWithPointer>(factory.Pointer, 6)(factory.Pointer, xmlDocument.Pointer, out var toastPointer));
        using var toast = new ComPointer(toastPointer);
        using (var toast2 = toast.As(Notification2))
        using (var tag = new HString("db" + Interlocked.Increment(ref count)))
        using (var group = new HString(Group))
        {
            Check(Call<PutString>(toast2.Pointer, 6)(toast2.Pointer, tag.Handle));
            Check(Call<PutString>(toast2.Pointer, 8)(toast2.Pointer, group.Handle));
        }
        Check(Call<PutPointer>(notifier.Pointer, 6)(notifier.Pointer, toast.Pointer));
        return true;
    }

    public void Clear()
    {
        using var manager = Factory("Windows.UI.Notifications.ToastNotificationManager", ManagerStatics2);
        Check(Call<GetPointer>(manager.Pointer, 6)(manager.Pointer, out var historyPointer));
        using var history = new ComPointer(historyPointer);
        using var group = new HString(Group);
        using var id = new HString(appId);
        Check(Call<PutTwoStrings>(history.Pointer, 7)(history.Pointer, group.Handle, id.Handle));
    }

    // ---- WinRT ABI --------------------------------------------------------------------------------
    // Interface ids and vtable slots from the Windows SDK (windows.ui.notifications.h and
    // windows.data.xml.dom.h). Slots 0-2 are IUnknown and 3-5 IInspectable.

    private static readonly Guid ManagerStatics = new("50AC103F-D235-4598-BBEF-98FE4D1A3AD4");
    private static readonly Guid ManagerStatics2 = new("7AB93C52-0E48-4750-BA9D-1A4113981847");
    private static readonly Guid NotificationFactory = new("04124B20-82C6-4229-B109-FD9ED4662B53");
    private static readonly Guid Notification2 = new("9DFB9FD1-143A-490E-90BF-B9FBA7132DE7");
    private static readonly Guid XmlDocument = new("F7F3A506-1E87-42D6-BCFB-B8C809FA5494");
    private static readonly Guid XmlDocumentIO = new("6CD0E74E-EE65-4489-9EBF-CA43E87BA637");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetWithString(IntPtr self, IntPtr value, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetWithPointer(IntPtr self, IntPtr value, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPointer(IntPtr self, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetInt(IntPtr self, out int result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutString(IntPtr self, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutPointer(IntPtr self, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutTwoStrings(IntPtr self, IntPtr first, IntPtr second);

    private static T Call<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static void Check(int result)
    {
        if (result < 0) Marshal.ThrowExceptionForHR(result);
    }

    private static ComPointer Factory(string className, Guid iid)
    {
        using var name = new HString(className);
        Check(RoGetActivationFactory(name.Handle, ref iid, out var factory));
        return new ComPointer(factory);
    }

    private sealed class ComPointer(IntPtr pointer) : IDisposable
    {
        public IntPtr Pointer { get; private set; } = pointer;

        public ComPointer As(Guid iid)
        {
            Check(Marshal.QueryInterface(Pointer, in iid, out var other));
            return new ComPointer(other);
        }

        public void Dispose()
        {
            if (Pointer != IntPtr.Zero) Marshal.Release(Pointer);
            Pointer = IntPtr.Zero;
        }
    }

    private sealed class HString : IDisposable
    {
        public IntPtr Handle { get; private set; }

        public HString(string value)
        {
            Check(WindowsCreateString(value, value.Length, out var handle));
            Handle = handle;
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) WindowsDeleteString(Handle);
            Handle = IntPtr.Zero;
        }
    }

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr className, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoActivateInstance(IntPtr className, out IntPtr instance);

    [DllImport("combase.dll", PreserveSig = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr handle);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr handle);

    [DllImport("shell32.dll", PreserveSig = true, CharSet = CharSet.Unicode)]
    private static extern int GetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] out string? appId);
}

/// <summary>The parts of a Windows notification that do not need Windows, kept apart so they can be tested anywhere.</summary>
internal static class ToastFormat
{
    public static byte[]? PngInIcon(byte[] icon)
    {
        if (icon.Length < 22 || BitConverter.ToUInt16(icon, 2) != 1 || BitConverter.ToUInt16(icon, 4) < 1) return null;
        int size = BitConverter.ToInt32(icon, 6 + 8), offset = BitConverter.ToInt32(icon, 6 + 12);
        if (offset < 0 || size < 8 || (long)offset + size > icon.Length) return null;
        var png = icon.AsSpan(offset, size);
        return png.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']) ? png.ToArray() : null;
    }

    /// <summary>The toast XML: generic template, protocol activation for the body and the button.</summary>
    public static string Xml(ToastContent content) =>
        new XElement("toast",
            new XAttribute("launch", content.Launch.ToString()), new XAttribute("activationType", "protocol"),
            new XElement("visual",
                new XElement("binding", new XAttribute("template", "ToastGeneric"),
                    new XElement("text", content.Heading),
                    new XElement("text", content.Body))),
            new XElement("actions",
                new XElement("action", new XAttribute("content", content.ActionTitle),
                    new XAttribute("activationType", "protocol"), new XAttribute("arguments", content.Action.ToString()))),
            content.Silent ? new XElement("audio", new XAttribute("silent", "true")) : null)
            .ToString(SaveOptions.DisableFormatting);
}
