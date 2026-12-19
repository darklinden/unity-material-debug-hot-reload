using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MaterialHotReload.EditorTools
{
    public sealed class AdbCommandResult
    {
        public int exitCode;
        public string standardOutput;
        public string standardError;
        public bool timedOut;

        public bool Succeeded
        {
            get { return !timedOut && exitCode == 0; }
        }

        public string CombinedOutput
        {
            get { return (standardOutput + "\n" + standardError).Trim(); }
        }
    }

    public sealed class AdbDeviceInfo
    {
        public string serial;
        public string state;
        public string details;

        public override string ToString()
        {
            return serial + "  [" + state + "]";
        }
    }

    public static class HotReloadAdb
    {
        private static bool IsWindows
        {
            get { return Path.DirectorySeparatorChar == '\\'; }
        }

        public static string FindAdbPath(string configuredPath)
        {
            List<string> candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                candidates.Add(configuredPath.Trim().Trim('"'));
            }

            string executable = IsWindows ? "adb.exe" : "adb";
            string[] roots =
            {
                Environment.GetEnvironmentVariable("ANDROID_HOME"),
                Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT")
            };
            foreach (string root in roots)
            {
                if (!string.IsNullOrWhiteSpace(root))
                {
                    candidates.Add(Path.Combine(root, "platform-tools", executable));
                }
            }

            string pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string entry in pathVariable.Split(Path.PathSeparator))
            {
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    candidates.Add(Path.Combine(entry.Trim(), executable));
                }
            }

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (IsWindows)
            {
                candidates.Add(Path.Combine(localAppData, "Android", "Sdk", "platform-tools", executable));
                candidates.Add(Path.Combine(home, "AppData", "Local", "Android", "Sdk", "platform-tools", executable));
                candidates.Add("C:\\Android\\Sdk\\platform-tools\\adb.exe");
            }
            else
            {
                candidates.Add(Path.Combine(home, "Library", "Android", "sdk", "platform-tools", executable));
                candidates.Add("/opt/home/Android/Sdk/platform-tools/adb");
                candidates.Add("/opt/homebrew/bin/adb");
                candidates.Add("/usr/local/bin/adb");
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate) && File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            return null;
        }

        public static AdbCommandResult Run(string adbPath, IList<string> arguments, int timeoutMilliseconds)
        {
            AdbCommandResult result = new AdbCommandResult();
            if (string.IsNullOrWhiteSpace(adbPath) || !File.Exists(adbPath))
            {
                result.exitCode = -1;
                result.standardError = "adb executable was not found";
                return result;
            }

            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = adbPath,
                Arguments = JoinArguments(arguments),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                using (Process process = new Process())
                {
                    process.StartInfo = startInfo;
                    process.Start();
                    System.Threading.Tasks.Task<string> output = process.StandardOutput.ReadToEndAsync();
                    System.Threading.Tasks.Task<string> error = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(timeoutMilliseconds))
                    {
                        result.timedOut = true;
                        try
                        {
                            process.Kill();
                        }
                        catch (InvalidOperationException)
                        {
                        }
                        process.WaitForExit();
                    }

                    result.exitCode = process.HasExited ? process.ExitCode : -1;
                    result.standardOutput = output.GetAwaiter().GetResult();
                    result.standardError = error.GetAwaiter().GetResult();
                }
            }
            catch (Exception exception)
            {
                result.exitCode = -1;
                result.standardError = exception.Message;
            }

            return result;
        }

        public static List<AdbDeviceInfo> ListDevices(string adbPath)
        {
            List<AdbDeviceInfo> devices = new List<AdbDeviceInfo>();
            AdbCommandResult result = Run(adbPath, new[] { "devices", "-l" }, 8000);
            if (!result.Succeeded)
            {
                return devices;
            }

            string[] lines = result.standardOutput.Replace("\r", string.Empty).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("List of devices", StringComparison.Ordinal) || trimmed.StartsWith("adb server", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal))
                {
                    continue;
                }

                string[] columns = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length < 2)
                {
                    continue;
                }

                AdbDeviceInfo device = new AdbDeviceInfo
                {
                    serial = columns[0],
                    state = columns[1],
                    details = columns.Length > 2 ? string.Join(" ", columns, 2, columns.Length - 2) : string.Empty
                };
                devices.Add(device);
            }

            return devices;
        }

        public static AdbCommandResult PrepareReverse(string adbPath, string serial, int port)
        {
            return PrepareReverse(adbPath, serial, port, port);
        }

        public static AdbCommandResult PrepareReverse(string adbPath, string serial, int devicePort, int hostPort)
        {
            return RunOnDevice(adbPath, serial, 8000, "reverse", "tcp:" + devicePort, "tcp:" + hostPort);
        }

        public static AdbCommandResult Install(string adbPath, string serial, string apkPath)
        {
            return RunOnDevice(adbPath, serial, 180000, "install", "-r", apkPath);
        }

        public static AdbCommandResult Launch(string adbPath, string serial, string packageName)
        {
            return RunOnDevice(adbPath, serial, 10000, "shell", "monkey", "-p", packageName, "-c", "android.intent.category.LAUNCHER", "1");
        }

        public static AdbCommandResult GetPid(string adbPath, string serial, string packageName)
        {
            return RunOnDevice(adbPath, serial, 5000, "shell", "pidof", packageName);
        }

        private static AdbCommandResult RunOnDevice(string adbPath, string serial, int timeoutMilliseconds, params string[] arguments)
        {
            List<string> all = new List<string>();
            if (!string.IsNullOrWhiteSpace(serial))
            {
                all.Add("-s");
                all.Add(serial);
            }
            all.AddRange(arguments);
            return Run(adbPath, all, timeoutMilliseconds);
        }

        private static string JoinArguments(IList<string> arguments)
        {
            StringBuilder builder = new StringBuilder();
            for (int index = 0; index < arguments.Count; index++)
            {
                if (index > 0)
                {
                    builder.Append(' ');
                }
                builder.Append(QuoteArgument(arguments[index]));
            }
            return builder.ToString();
        }

        private static string QuoteArgument(string argument)
        {
            if (string.IsNullOrEmpty(argument))
            {
                return "\"\"";
            }

            if (argument.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                return argument;
            }

            StringBuilder builder = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                }
                else if (character == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        builder.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    builder.Append(character);
                }
            }

            if (backslashes > 0)
            {
                builder.Append('\\', backslashes * 2);
            }
            builder.Append('"');
            return builder.ToString();
        }
    }
}
