using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// すべての P/Invoke（advapi32.dll, dnsapi.dll 等）で System32 のみから DLL を検索させる。
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
[assembly: InternalsVisibleTo("DbDServerGuard.Tests")]
