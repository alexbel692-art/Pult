using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Shturval.Agent;

/// <summary>Пользователь, который сейчас вошёл в Windows: его рабочий стол и действия от его имени.</summary>
sealed class UserContext : IDisposable
{
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint session, out IntPtr token);
    [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    readonly SafeAccessTokenHandle _token;
    public string Desktop { get; }
    public string LocalAppData { get; }

    UserContext(SafeAccessTokenHandle token, string desktop, string local) { _token = token; Desktop = desktop; LocalAppData = local; }

    /// <summary>null — никто не вошёл.</summary>
    public static UserContext? Active()
    {
        uint session = Native.WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF || !WTSQueryUserToken(session, out var raw)) return null;
        var token = new SafeAccessTokenHandle(raw);
        // рабочий стол (учитывает OneDrive и перенаправление) и локальные данные программ
        var desktop = Folder(raw, "B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
        var local = Folder(raw, "F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        if (desktop == null || local == null) { token.Dispose(); return null; }
        return new UserContext(token, desktop, local);
    }

    static string? Folder(IntPtr token, string guid)
    {
        var id = new Guid(guid);
        int hr = SHGetKnownFolderPath(ref id, 0, token, out var p);
        try { return hr == 0 ? Marshal.PtrToStringUni(p) : null; }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    public T Run<T>(Func<T> f) => WindowsIdentity.RunImpersonated(_token, f);
    public void Dispose() => _token.Dispose();
}
