using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Ink_Canvas.Helpers
{
    internal static class DataLayoutMigrator
    {
        private static readonly HashSet<string> ReservedPluginSubdirectories =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                AppPaths.InstalledPluginsDirectoryName,
                AppPaths.PluginConfigsDirectoryName,
                AppPaths.PluginPackagesDirectoryName,
                AppPaths.PluginCacheDirectoryName
            };

        private static readonly HashSet<string> ReservedLogSubdirectories =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                AppPaths.AppLogsDirectoryName,
                AppPaths.CrashLogsDirectoryName,
                AppPaths.DiagnosticLogsDirectoryName,
                AppPaths.LogPluginsDirectoryName
            };

        public static void EnsureMigrated(string dataRoot)
        {
            if (string.IsNullOrWhiteSpace(dataRoot)) return;
            dataRoot = AppPaths.NormalizeDirectory(dataRoot);

            string conflictRoot = Path.Combine(
                dataRoot,
                AppPaths.UpdateDirectoryName,
                "layout-migration-conflicts",
                DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));

            string pluginsRoot = AppPaths.GetPluginsDirectory(dataRoot);
            string installedPlugins = AppPaths.GetInstalledPluginsDirectory(dataRoot);
            string pluginConfigs = AppPaths.GetPluginConfigsDirectory(dataRoot);
            string pluginPackages = AppPaths.GetPluginPackagesDirectory(dataRoot);
            string pluginCache = AppPaths.GetPluginCacheDirectory(dataRoot);

            TryCreateDirectory(pluginsRoot);
            TryCreateDirectory(installedPlugins);
            TryCreateDirectory(pluginConfigs);
            TryCreateDirectory(pluginPackages);
            TryCreateDirectory(pluginCache);

            MoveChildrenExceptReserved(
                pluginsRoot,
                installedPlugins,
                ReservedPluginSubdirectories,
                conflictRoot,
                Path.Combine(AppPaths.PluginsDirectoryName, AppPaths.InstalledPluginsDirectoryName));
            MoveOrMergeDirectory(
                Path.Combine(dataRoot, "PluginConfigs"),
                pluginConfigs,
                conflictRoot,
                Path.Combine(AppPaths.PluginsDirectoryName, AppPaths.PluginConfigsDirectoryName));
            MoveOrMergeDirectory(
                Path.Combine(dataRoot, "PluginPackages"),
                pluginPackages,
                conflictRoot,
                Path.Combine(AppPaths.PluginsDirectoryName, AppPaths.PluginPackagesDirectoryName));
            MoveOrMergeDirectory(
                Path.Combine(dataRoot, "PluginMarketCache"),
                pluginCache,
                conflictRoot,
                Path.Combine(AppPaths.PluginsDirectoryName, AppPaths.PluginCacheDirectoryName));

            string logsRoot = AppPaths.GetLogsDirectory(dataRoot);
            string appLogs = AppPaths.GetAppLogsDirectory(dataRoot);
            string crashLogs = AppPaths.GetCrashLogsDirectory(dataRoot);
            string diagnosticLogs = AppPaths.GetDiagnosticLogsDirectory(dataRoot);
            string pluginLogs = AppPaths.GetPluginLogsDirectory(dataRoot);

            TryCreateDirectory(logsRoot);
            TryCreateDirectory(appLogs);
            TryCreateDirectory(crashLogs);
            TryCreateDirectory(diagnosticLogs);
            TryCreateDirectory(pluginLogs);

            MoveLegacyLogsRoot(
                logsRoot,
                appLogs,
                diagnosticLogs,
                ReservedLogSubdirectories,
                conflictRoot,
                AppPaths.LogsDirectoryName);
            MoveFileIfExists(
                Path.Combine(dataRoot, "Log.txt"),
                Path.Combine(appLogs, "Log.txt"),
                conflictRoot,
                Path.Combine(AppPaths.LogsDirectoryName, AppPaths.AppLogsDirectoryName, "Log.txt"));
            MoveOrMergeDirectory(
                Path.Combine(dataRoot, "Crashes"),
                crashLogs,
                conflictRoot,
                Path.Combine(AppPaths.LogsDirectoryName, AppPaths.CrashLogsDirectoryName));
            MoveLegacyPluginLogs(
                Path.Combine(dataRoot, "PluginLogs"),
                pluginLogs,
                conflictRoot);
        }

        // 与启动器（InkCanvas.Launcher/Program.cs 的 LegacyPersistentDirectories/Files）保持一致；
        // Update 目录归启动器/更新器管理，不在此搬迁。
        private static readonly string[] LegacyInstallRootDataDirectories =
        {
            "Configs",
            "Plugins",
            "PluginPackages",
            "PluginConfigs",
            "PluginMarketCache",
            "PluginLogs",
            "Logs",
            "Crashes",
            "Saves",
            "Backups",
            "FloatingBarThemes",
            "Automations",
            "Fonts",
            "ShortcutIcons",
            "pictures"
        };

        private static readonly string[] LegacyInstallRootDataFiles =
        {
            "Names.txt",
            "Replace.txt",
            "device_id.dat",
            "usage_stats.enc",
            "startup-count",
            "toolbar_motion_trace.flag",
            "calibration.json",
            "StartupPathAcknowledgements.txt",
            "Log.txt"
        };

        /// <summary>
        /// 覆盖安装/升级抢救：旧版扁平布局把 Configs、Saves 等持久化数据直接放在安装根目录，
        /// 版本化布局（app-&lt;version&gt; + data）的数据根是 data\。覆盖安装后若首启未经过启动器
        /// 布局迁移（例如直接运行 app-&lt;version&gt; 内层 exe、更新模式首启），应用会读不到
        /// data\Configs\Settings.json 而重新弹出首次配置向导（OOBE）、其余数据全部回默认；
        /// 且后续启动器迁移会把旧配置降级为冲突文件。此方法在数据根还没有用户配置时，
        /// 把安装根的旧版持久化数据搬进数据根。
        /// </summary>
        /// <remarks>
        /// 触发条件刻意收紧：仅当 data\Configs\Settings.json 缺失时执行。数据根已存在的文件
        /// 一律不动（源文件保持原位，交给启动器下次布局迁移按冲突规则处理）；安装根与数据根
        /// 相同（扁平布局/CI 构建）时为空操作。所有单项失败均为尽力而为，不阻断启动。
        /// </remarks>
        /// <returns>是否至少搬迁了一个文件或目录。</returns>
        public static bool EnsureLegacyInstallRootDataRescued(string installRoot, string dataRoot)
        {
            if (string.IsNullOrWhiteSpace(installRoot) || string.IsNullOrWhiteSpace(dataRoot)) return false;
            installRoot = AppPaths.NormalizeDirectory(installRoot);
            dataRoot = AppPaths.NormalizeDirectory(dataRoot);
            if (string.Equals(installRoot, dataRoot, StringComparison.OrdinalIgnoreCase)) return false;
            if (File.Exists(Path.Combine(dataRoot, "Configs", "Settings.json"))) return false;

            bool movedAny = false;
            foreach (string directoryName in LegacyInstallRootDataDirectories)
            {
                string source = Path.Combine(installRoot, directoryName);
                if (!Directory.Exists(source)) continue;
                movedAny |= MoveDirectoryTreeInto(source, Path.Combine(dataRoot, directoryName));
            }

            foreach (string fileName in LegacyInstallRootDataFiles)
            {
                string source = Path.Combine(installRoot, fileName);
                if (!File.Exists(source)) continue;
                string destination = Path.Combine(dataRoot, fileName);
                if (File.Exists(destination)) continue;
                movedAny |= TryMoveFile(source, destination);
            }

            return movedAny;
        }

        private static bool MoveDirectoryTreeInto(string source, string destination)
        {
            bool movedAny = false;
            try
            {
                if (!Directory.Exists(destination))
                {
                    TryCreateDirectory(Path.GetDirectoryName(destination));
                    Directory.Move(source, destination);
                    return true;
                }

                foreach (string file in Directory.GetFiles(source))
                {
                    string target = Path.Combine(destination, Path.GetFileName(file));
                    if (!File.Exists(target)) movedAny |= TryMoveFile(file, target);
                }

                foreach (string subDirectory in Directory.GetDirectories(source))
                {
                    movedAny |= MoveDirectoryTreeInto(
                        subDirectory,
                        Path.Combine(destination, Path.GetFileName(subDirectory)));
                }

                TryDeleteIfEmpty(source);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] MoveDirectoryTreeInto failed for {source}: {ex.Message}");
            }
            return movedAny;
        }

        private static bool TryMoveFile(string source, string destination)
        {
            try
            {
                TryCreateDirectory(Path.GetDirectoryName(destination));
                File.Move(source, destination);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] TryMoveFile failed for {source}: {ex.Message}");
                return false;
            }
        }

        private static void MoveLegacyLogsRoot(
            string logsRoot,
            string appLogs,
            string diagnosticLogs,
            HashSet<string> reservedNames,
            string conflictRoot,
            string relativeRoot)
        {
            try
            {
                if (!Directory.Exists(logsRoot)) return;
                foreach (string file in Directory.GetFiles(logsRoot))
                {
                    string name = Path.GetFileName(file);
                    string destinationRoot = IsDiagnosticLogFile(name) ? diagnosticLogs : appLogs;
                    string relativeDirectory = IsDiagnosticLogFile(name)
                        ? AppPaths.DiagnosticLogsDirectoryName
                        : AppPaths.AppLogsDirectoryName;
                    MoveFileIfExists(
                        file,
                        Path.Combine(destinationRoot, name),
                        conflictRoot,
                        Path.Combine(relativeRoot, relativeDirectory, name));
                }

                foreach (string directory in Directory.GetDirectories(logsRoot))
                {
                    string name = Path.GetFileName(directory);
                    if (reservedNames.Contains(name)) continue;
                    MoveOrMergeDirectory(
                        directory,
                        Path.Combine(appLogs, name),
                        conflictRoot,
                        Path.Combine(relativeRoot, AppPaths.AppLogsDirectoryName, name));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] MoveLegacyLogsRoot failed: {ex.Message}");
            }
        }

        private static bool IsDiagnosticLogFile(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            return fileName.StartsWith("MemoryBreakdown_", StringComparison.OrdinalIgnoreCase) ||
                   fileName.StartsWith("BarTrace_", StringComparison.OrdinalIgnoreCase) ||
                   fileName.StartsWith("TouchSuite.App_", StringComparison.OrdinalIgnoreCase);
        }

        private static void MoveLegacyPluginLogs(
            string legacyRoot,
            string pluginLogsRoot,
            string conflictRoot)
        {
            if (!Directory.Exists(legacyRoot)) return;
            try
            {
                foreach (string file in Directory.GetFiles(legacyRoot))
                {
                    string name = Path.GetFileName(file);
                    string pluginId = Path.GetFileNameWithoutExtension(name);
                    if (string.IsNullOrWhiteSpace(pluginId)) pluginId = "unknown";
                    MoveFileIfExists(
                        file,
                        Path.Combine(pluginLogsRoot, pluginId, name),
                        conflictRoot,
                        Path.Combine(
                            AppPaths.LogsDirectoryName,
                            AppPaths.LogPluginsDirectoryName,
                            pluginId,
                            name));
                }

                foreach (string directory in Directory.GetDirectories(legacyRoot))
                {
                    string name = Path.GetFileName(directory);
                    MoveOrMergeDirectory(
                        directory,
                        Path.Combine(pluginLogsRoot, name),
                        conflictRoot,
                        Path.Combine(
                            AppPaths.LogsDirectoryName,
                            AppPaths.LogPluginsDirectoryName,
                            name));
                }

                TryDeleteIfEmpty(legacyRoot);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] MoveLegacyPluginLogs failed: {ex.Message}");
            }
        }

        private static void MoveChildrenExceptReserved(
            string sourceRoot,
            string destinationRoot,
            HashSet<string> reservedNames,
            string conflictRoot,
            string relativeRoot)
        {
            try
            {
                if (!Directory.Exists(sourceRoot)) return;
                foreach (string file in Directory.GetFiles(sourceRoot))
                {
                    string name = Path.GetFileName(file);
                    MoveFileIfExists(
                        file,
                        Path.Combine(destinationRoot, name),
                        conflictRoot,
                        Path.Combine(relativeRoot, name));
                }

                foreach (string directory in Directory.GetDirectories(sourceRoot))
                {
                    string name = Path.GetFileName(directory);
                    if (reservedNames.Contains(name)) continue;
                    MoveOrMergeDirectory(
                        directory,
                        Path.Combine(destinationRoot, name),
                        conflictRoot,
                        Path.Combine(relativeRoot, name));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] MoveChildrenExceptReserved failed: {ex.Message}");
            }
        }

        private static void MoveOrMergeDirectory(
            string source,
            string destination,
            string conflictRoot,
            string relativePath)
        {
            if (!Directory.Exists(source)) return;
            try
            {
                if (File.Exists(destination))
                {
                    MoveToConflict(source, relativePath, conflictRoot);
                    return;
                }

                if (!Directory.Exists(destination))
                {
                    TryCreateDirectory(Path.GetDirectoryName(destination));
                    Directory.Move(source, destination);
                    return;
                }

                foreach (string file in Directory.GetFiles(source))
                {
                    string name = Path.GetFileName(file);
                    MoveFileIfExists(
                        file,
                        Path.Combine(destination, name),
                        conflictRoot,
                        Path.Combine(relativePath, name));
                }

                foreach (string directory in Directory.GetDirectories(source))
                {
                    string name = Path.GetFileName(directory);
                    MoveOrMergeDirectory(
                        directory,
                        Path.Combine(destination, name),
                        conflictRoot,
                        Path.Combine(relativePath, name));
                }

                TryDeleteIfEmpty(source);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] MoveOrMergeDirectory failed for {source}: {ex.Message}");
            }
        }

        private static void MoveFileIfExists(
            string source,
            string destination,
            string conflictRoot,
            string relativePath)
        {
            if (!File.Exists(source)) return;
            try
            {
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    MoveToConflict(source, relativePath, conflictRoot);
                    return;
                }

                TryCreateDirectory(Path.GetDirectoryName(destination));
                File.Move(source, destination);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] MoveFileIfExists failed for {source}: {ex.Message}");
            }
        }

        private static void MoveToConflict(string source, string relativePath, string conflictRoot)
        {
            string target = Path.Combine(conflictRoot, relativePath);
            TryCreateDirectory(Path.GetDirectoryName(target));
            target = GetAvailableConflictPath(target);
            if (Directory.Exists(source))
                Directory.Move(source, target);
            else if (File.Exists(source))
                File.Move(source, target);
        }

        private static string GetAvailableConflictPath(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            string directory = Path.GetDirectoryName(path);
            string stem = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            for (int i = 2; i < 1000; i++)
            {
                string candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                    return candidate;
            }
            return path + "." + Guid.NewGuid().ToString("N");
        }

        private static void TryCreateDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DataLayoutMigrator] CreateDirectory failed for {directory}: {ex.Message}");
            }
        }

        private static void TryDeleteIfEmpty(string directory)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch
            {
            }
        }
    }
}
