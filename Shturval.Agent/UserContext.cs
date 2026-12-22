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

    UserContext(SafeAccessTokenHandle token, string desktop) { _token = token; Desktop = desktop; }

    /// <summary>null — никто не вошёл.</summary>
    public static UserContext? Active()
    {
        uint session = Native.WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF || !WTSQueryUserToken(session, out var raw)) return null;
        var token = new SafeAccessTokenHandle(raw);
        var id = new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"); // рабочий стол (учитывает OneDrive и перенаправление)
        int hr = SHGetKnownFolderPath(ref id, 0, raw, out var p);
        try
        {
            if (hr != 0) { token.Dispose(); return null; }
            return new UserContext(token, Marshal.PtrToStringUni(p)!);
        }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    public T Run<T>(Func<T> f) => WindowsIdentity.RunImpersonated(_token, f);
    public void Dispose() => _token.Dispose();
}
