using System.Runtime.InteropServices;

// すべての P/Invoke（dnsapi.dll, advapi32.dll, user32.dll 等）で System32 のみから DLL を検索させ、
// ダウンロードフォルダ等での DLL サイドローディングを防ぐ。
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
