using System.IO;
using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TBarX.Core;

public sealed record PinnedAppEntry(
    string DisplayName,
    string ShortcutPath,
    string TargetPath,
    string Arguments,
    string ProcessName,
    bool IsFileExplorer,
    ImageSource? Icon,
    string LaunchFileName = "",
    string LaunchArguments = "",
    string Aliases = "",
    string AppUserModelId = "");

/// <summary>
/// Lee y resuelve las aplicaciones ancladas en la barra de tareas de Windows 10
/// desde %AppData%\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar
/// usando COM IShellLinkW/IPersistFile y SHGetFileInfo (sin paquetes externos).
/// </summary>
public sealed class PinnedAppsService
{
    private const int MaxPathBuffer = 520;
    private const int MaxArgsBuffer = 1024;
    private const uint SlrNoUi = 0x1;
    private const uint StgmRead = 0x0;

    private static readonly string PinnedFolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellItemImageFactory = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, (DateTime LastWriteUtc, PinnedAppEntry Entry)> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _startMenuLock = new();
    private Task<IReadOnlyList<PinnedAppEntry>>? _startMenuAppsTask;

    public string FolderPath => PinnedFolderPath;

    /// <summary>
    /// Devuelve la lista actual de apps ancladas reutilizando caché para los accesos directos sin cambios.
    /// </summary>
    public IReadOnlyList<PinnedAppEntry> LoadPinnedApps()
    {
        return LoadShortcuts(PinnedFolderPath, SearchOption.TopDirectoryOnly);
    }

    public Task<IReadOnlyList<PinnedAppEntry>> LoadStartMenuAppsAsync()
    {
        lock (_startMenuLock)
        {
            return _startMenuAppsTask ??= Task.Run(() =>
            {
                try
                {
                    return LoadStartMenuApps();
                }
                catch (Exception exception)
                {
                    App.LogException("Loading Start menu app catalog", exception);
                    return [];
                }
            });
        }
    }

    private IReadOnlyList<PinnedAppEntry> LoadStartMenuApps()
    {
        string commonPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Microsoft\Windows\Start Menu\Programs");
        string userPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Start Menu\Programs");
        string teamsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\Teams");

        var entries = LoadShortcuts([commonPrograms, userPrograms], SearchOption.AllDirectories).ToList();
        entries.AddRange(LoadShortcuts(teamsFolder, SearchOption.TopDirectoryOnly));
        IReadOnlyList<PinnedAppEntry> storeApps = LoadStoreApps();
        PinnedAppEntry? teamsStoreApp = storeApps.FirstOrDefault(app =>
            app.DisplayName.Contains("Teams", StringComparison.OrdinalIgnoreCase));

        AddSystemTools(entries, teamsStoreApp);
        foreach (PinnedAppEntry app in storeApps)
        {
            if (!entries.Any(existing =>
                    existing.AppUserModelId.Equals(app.AppUserModelId, StringComparison.OrdinalIgnoreCase) ||
                    existing.DisplayName.Equals(app.DisplayName, StringComparison.CurrentCultureIgnoreCase)))
            {
                entries.Add(app);
            }
        }

        return entries
            .GroupBy(entry => entry.ShortcutPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(entry => entry.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public string? PinApp(PinnedAppEntry app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Directory.CreateDirectory(PinnedFolderPath);

        PinnedAppEntry? alreadyPinned = LoadPinnedApps().FirstOrDefault(candidate => MatchesApp(candidate, app));
        if (alreadyPinned != null)
        {
            return alreadyPinned.ShortcutPath;
        }

        string target = !string.IsNullOrWhiteSpace(app.LaunchFileName)
            ? app.LaunchFileName
            : !string.IsNullOrWhiteSpace(app.TargetPath)
                ? app.TargetPath
                : app.ShortcutPath;
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        string name = SanitizeShortcutName(app.DisplayName);
        string shortcutPath = Path.Combine(PinnedFolderPath, $"{name}.lnk");
        for (int suffix = 2; File.Exists(shortcutPath); suffix++)
        {
            shortcutPath = Path.Combine(PinnedFolderPath, $"{name} ({suffix}).lnk");
        }

        Type? shellLinkType = Type.GetTypeFromCLSID(ClsidShellLink, throwOnError: false);
        if (shellLinkType == null)
        {
            return null;
        }

        object? comObject = null;
        try
        {
            comObject = Activator.CreateInstance(shellLinkType);
            if (comObject is not IShellLinkW shellLink || comObject is not IPersistFile persistFile)
            {
                return null;
            }

            shellLink.SetPath(target);
            shellLink.SetArguments(!string.IsNullOrWhiteSpace(app.LaunchFileName)
                ? app.LaunchArguments
                : app.Arguments);
            shellLink.SetDescription(app.DisplayName);
            persistFile.Save(shortcutPath, true);
            lock (_cacheLock)
            {
                _cache.Remove(shortcutPath);
            }

            return shortcutPath;
        }
        catch (COMException exception)
        {
            App.LogException("Creating pinned Start menu shortcut", exception);
            return null;
        }
        finally
        {
            if (comObject != null && Marshal.IsComObject(comObject))
            {
                Marshal.FinalReleaseComObject(comObject);
            }
        }
    }

    public PinnedAppEntry? FindPinnedApp(PinnedAppEntry app)
        => LoadPinnedApps().FirstOrDefault(candidate => MatchesApp(candidate, app));

    public static bool MatchesApp(PinnedAppEntry candidate, PinnedAppEntry app)
    {
        if (!string.IsNullOrWhiteSpace(app.AppUserModelId) &&
            candidate.Arguments.Contains(app.AppUserModelId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string expectedTarget = app.TargetPath;
        string candidateTarget = !string.IsNullOrWhiteSpace(candidate.TargetPath)
            ? candidate.TargetPath
            : candidate.LaunchFileName;
        if (string.IsNullOrWhiteSpace(expectedTarget) || string.IsNullOrWhiteSpace(candidateTarget))
        {
            return candidate.DisplayName.Equals(app.DisplayName, StringComparison.CurrentCultureIgnoreCase);
        }

        string expectedArguments = !string.IsNullOrWhiteSpace(app.LaunchFileName)
            ? app.LaunchArguments
            : app.Arguments;
        return expectedTarget.Equals(candidateTarget, StringComparison.OrdinalIgnoreCase) &&
               expectedArguments.Equals(candidate.Arguments, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeShortcutName(string name)
    {
        string invalid = new(Path.GetInvalidFileNameChars());
        string safeName = new string(name.Where(character => !invalid.Contains(character)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safeName) ? "Aplicación" : safeName;
    }

    private static void AddSystemTools(List<PinnedAppEntry> entries, PinnedAppEntry? teamsStoreApp)
    {
        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string powerShell = Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe");
        PinnedAppEntry[] tools =
        [
            CreateSystemTool("Símbolo del sistema", "cmd.exe", Path.Combine(system, "cmd.exe"), "", "cmd"),
            CreateSystemTool("Windows PowerShell", "powershell.exe", powerShell, "", "powershell, pwsh"),
            CreateSystemTool("Panel de control", "control.exe", Path.Combine(system, "control.exe"), "", "control"),
            CreateSystemTool("Administrador de tareas", "taskmgr.exe", Path.Combine(system, "taskmgr.exe"), "", "taskmgr"),
            CreateSystemTool("Configuración de Windows", "ms-settings:", "ms-settings:", "", "Configuración, Settings"),
            CreateSystemTool("Explorador de archivos", "explorer.exe", Path.Combine(system, "explorer.exe"), "", "Explorador, File Explorer"),
            CreateSystemTool("Editor del Registro", "regedit.exe", Path.Combine(system, "regedit.exe"), "", "regedit"),
            CreateSystemTool("Ejecutar", "explorer.exe", Path.Combine(system, "explorer.exe"),
                "shell:::{2559a1f3-21d7-11d4-bdaf-00c04f60b9f0}", "Run")
        ];

        foreach (PinnedAppEntry tool in tools)
        {
            int existingIndex = entries.FindIndex(existing =>
                existing.DisplayName.Equals(tool.DisplayName, StringComparison.CurrentCultureIgnoreCase));
            if (existingIndex < 0)
            {
                entries.Add(tool);
            }
            else
            {
                entries[existingIndex] = entries[existingIndex] with
                {
                    Aliases = CombineAliases(entries[existingIndex].Aliases, tool.Aliases)
                };
            }
        }

        string teamsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\Teams");
        string teamsExe = Path.Combine(teamsFolder, @"current\Teams.exe");
        int teamsIndex = entries.FindIndex(entry =>
            entry.DisplayName.Contains("Teams", StringComparison.OrdinalIgnoreCase));
        if (teamsIndex >= 0)
        {
            entries[teamsIndex] = entries[teamsIndex] with
            {
                Aliases = CombineAliases(entries[teamsIndex].Aliases, "Teams, Microsoft Teams, ms-teams")
            };
            return;
        }

        if (teamsStoreApp != null)
        {
            entries.Add(teamsStoreApp with { DisplayName = "Microsoft Teams", Aliases = "Teams, ms-teams" });
        }
        else if (File.Exists(teamsExe))
        {
            entries.Add(CreateSystemTool("Microsoft Teams", teamsExe, teamsExe, "", "Teams, ms-teams"));
        }
        else
        {
            entries.Add(CreateSystemTool("Microsoft Teams", "ms-teams:", "ms-teams:", "", "Teams"));
        }
    }

    private static string CombineAliases(string existing, string added)
        => string.Join(", ", new[] { existing, added }
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Distinct(StringComparer.CurrentCultureIgnoreCase));

    private static PinnedAppEntry CreateSystemTool(
        string name,
        string shortcutPath,
        string targetPath,
        string arguments,
        string aliases)
    {
        string launchFileName = targetPath;
        string launchArguments = arguments;
        if (targetPath.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase) ||
            targetPath.StartsWith("ms-teams:", StringComparison.OrdinalIgnoreCase))
        {
            launchFileName = targetPath;
            launchArguments = string.Empty;
        }
        string iconPath = targetPath;
        if (targetPath.Equals("ms-settings:", StringComparison.OrdinalIgnoreCase))
        {
            iconPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                @"ImmersiveControlPanel\SystemSettings.exe");
        }

        if (!File.Exists(iconPath))
        {
            iconPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "control.exe");
        }

        return new PinnedAppEntry(
            name,
            $"system:{shortcutPath}:{arguments}",
            targetPath,
            arguments,
            Path.GetFileNameWithoutExtension(targetPath),
            name.Equals("Explorador de archivos", StringComparison.OrdinalIgnoreCase),
            ExtractIconFromPath(iconPath),
            launchFileName,
            launchArguments,
            aliases);
    }

    private static IReadOnlyList<PinnedAppEntry> LoadStoreApps()
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    ArgumentList =
                    {
                        "-NoProfile",
                        "-NonInteractive",
                        "-Command",
                        "Get-StartApps | ForEach-Object { Write-Output ($_.Name + \"`t\" + $_.AppID) }"
                    }
                }
            };
            if (!process.Start())
            {
                return [];
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                return [];
            }

            var apps = new List<PinnedAppEntry>();
            foreach (string line in output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('\t', 2);
                if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]))
                {
                    continue;
                }

                string appId = parts[1].Trim();
                string parsingName = $@"shell:AppsFolder\{appId}";
                apps.Add(new PinnedAppEntry(
                    parts[0].Trim(),
                    parsingName,
                    parsingName,
                    appId,
                    string.Empty,
                    false,
                    ExtractAppsFolderIcon(parsingName),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "explorer.exe"),
                    parsingName,
                    appId.Contains("Teams", StringComparison.OrdinalIgnoreCase)
                        ? $"Teams, Microsoft Teams, {appId}"
                        : appId,
                    appId));
            }

            return apps;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            App.LogException("Scanning Windows Start apps", exception);
            return [];
        }
    }

    private static ImageSource? ExtractAppsFolderIcon(string parsingName)
    {
        IShellItemImageFactory? factory = null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            Guid iid = IidShellItemImageFactory;
            int result = SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out factory);
            if (result < 0 || factory == null || factory.GetImage(new SIZE(64, 64), 0x20, out bitmap) < 0 ||
                bitmap == IntPtr.Zero)
            {
                return null;
            }

            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                bitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (bitmap != IntPtr.Zero)
            {
                Win32Native.DeleteObject(bitmap);
            }

            if (factory != null && Marshal.IsComObject(factory))
            {
                Marshal.FinalReleaseComObject(factory);
            }
        }
    }

    private IReadOnlyList<PinnedAppEntry> LoadShortcuts(string folder, SearchOption searchOption)
        => LoadShortcuts([folder], searchOption);

    private IReadOnlyList<PinnedAppEntry> LoadShortcuts(IEnumerable<string> folders, SearchOption searchOption)
    {
        string[] folderPaths = folders
            .Select(folder => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .ToArray();
        var files = new List<string>();
        foreach (string folder in folderPaths)
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            try
            {
                files.AddRange(Directory.EnumerateFiles(folder, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = searchOption == SearchOption.AllDirectories,
                    IgnoreInaccessible = true
                }));
            }
            catch (UnauthorizedAccessException)
            {
                // Ignorar carpetas de accesos directos sin permisos de lectura.
            }
            catch (IOException)
            {
                // Ignorar carpetas que desaparezcan durante el escaneo.
            }
        }

        string[] shortcutPaths = files
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var currentPaths = new HashSet<string>(shortcutPaths, StringComparer.OrdinalIgnoreCase);
        string[] staleKeys;
        lock (_cacheLock)
        {
            staleKeys = _cache.Keys
                .Where(key => folderPaths.Any(folder => key.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) &&
                              !currentPaths.Contains(key))
                .ToArray();
            foreach (string staleKey in staleKeys)
            {
                _cache.Remove(staleKey);
            }
        }

        var result = new List<PinnedAppEntry>(shortcutPaths.Length);
        foreach (string path in shortcutPaths)
        {
            PinnedAppEntry? entry = LoadShortcut(path);
            if (entry != null)
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private PinnedAppEntry? LoadShortcut(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.Hidden) != 0)
            {
                return null;
            }

            DateTime writeUtc = info.LastWriteTimeUtc;
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == writeUtc)
                {
                    return cached.Entry;
                }
            }

            PinnedAppEntry? entry = ReadShortcut(path);
            if (entry != null)
            {
                lock (_cacheLock)
                {
                    _cache[path] = (writeUtc, entry);
                }
            }

            return entry;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static PinnedAppEntry? ReadShortcut(string lnkPath)
    {
        string displayName = Path.GetFileNameWithoutExtension(lnkPath).Trim();
        if (string.IsNullOrEmpty(displayName))
        {
            return null;
        }

        string targetPath = string.Empty;
        string arguments = string.Empty;
        string iconLocation = string.Empty;

        Type? shellLinkType = Type.GetTypeFromCLSID(ClsidShellLink, throwOnError: false);
        if (shellLinkType != null)
        {
            object? comObj = null;
            try
            {
                comObj = Activator.CreateInstance(shellLinkType);
                if (comObj is IPersistFile persistFile && comObj is IShellLinkW shellLink)
                {
                    persistFile.Load(lnkPath, StgmRead);

                    var pathSb = new StringBuilder(MaxPathBuffer);
                    shellLink.GetPath(pathSb, pathSb.Capacity, IntPtr.Zero, SlrNoUi);
                    targetPath = NormalizePath(pathSb.ToString());

                    var argsSb = new StringBuilder(MaxArgsBuffer);
                    shellLink.GetArguments(argsSb, argsSb.Capacity);
                    arguments = argsSb.ToString().Trim();

                    var iconSb = new StringBuilder(MaxPathBuffer);
                    shellLink.GetIconLocation(iconSb, iconSb.Capacity, out _);
                    iconLocation = NormalizePath(iconSb.ToString());
                }
            }
            catch
            {
                // Si COM no puede resolver el destino, se conserva el .lnk igualmente para lanzarlo via Shell
            }
            finally
            {
                if (comObj != null && Marshal.IsComObject(comObj))
                {
                    Marshal.FinalReleaseComObject(comObj);
                }
            }
        }

        string processName = !string.IsNullOrEmpty(targetPath)
            ? Path.GetFileNameWithoutExtension(targetPath)
            : string.Empty;

        bool isExplorerTarget = processName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
        bool isExplorerName = displayName.Equals("File Explorer", StringComparison.OrdinalIgnoreCase)
                              || displayName.Equals("Explorador de archivos", StringComparison.OrdinalIgnoreCase);
        bool isFileExplorer = string.IsNullOrEmpty(arguments) &&
                              ((string.IsNullOrEmpty(targetPath) && isExplorerName) || isExplorerTarget);

        bool targetIsExecutable = Path.GetExtension(targetPath)
            .Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath);

        ImageSource? icon = (targetIsExecutable ? ExtractIconFromPath(targetPath) : null)
                            ?? (!string.IsNullOrEmpty(iconLocation) && File.Exists(iconLocation)
                                ? ExtractIconFromPath(iconLocation)
                                : null)
                            ?? ExtractIconFromPath(lnkPath)
                            ?? (!targetIsExecutable && !string.IsNullOrEmpty(targetPath) && File.Exists(targetPath)
                                ? ExtractIconFromPath(targetPath)
                                : null);

        return new PinnedAppEntry(
            DisplayName: displayName,
            ShortcutPath: lnkPath,
            TargetPath: targetPath,
            Arguments: arguments,
            ProcessName: processName,
            IsFileExplorer: isFileExplorer,
            Icon: icon,
            LaunchFileName: string.Empty,
            LaunchArguments: string.Empty);
    }

    private static string NormalizePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        string expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
        try
        {
            return Path.GetFullPath(expanded);
        }
        catch
        {
            return expanded;
        }
    }

    private static ImageSource? ExtractIconFromPath(string filePath)
    {
        var shfi = new Win32Native.SHFILEINFO();
        IntPtr result = Win32Native.SHGetFileInfo(
            filePath,
            0,
            ref shfi,
            (uint)Marshal.SizeOf<Win32Native.SHFILEINFO>(),
            Win32Native.SHGFI_ICON | Win32Native.SHGFI_LARGEICON);

        if (shfi.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (result == IntPtr.Zero)
            {
                return null;
            }

            BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                shfi.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
        finally
        {
            Win32Native.DestroyIcon(shfi.hIcon);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct SIZE(int cx, int cy)
    {
        public readonly int Width = cx;
        public readonly int Height = cy;
    }

    [ComImport]
    [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string path,
        IntPtr bindContext,
        ref Guid interfaceId,
        out IShellItemImageFactory? item);

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);

        [PreserveSig]
        int IsDirty();

        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);

        void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);

        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName);

        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
