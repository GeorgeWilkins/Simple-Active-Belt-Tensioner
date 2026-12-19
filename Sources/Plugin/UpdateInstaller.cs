using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace User.ActiveBeltTensioner
{
    internal static class UpdateInstaller
    {
        public static async Task PrepareAndLaunch(string releaseUrl, CancellationToken cancellationToken)
        {
            string workspace = Path.Combine(Path.GetTempPath(), "SABT_" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(workspace);

            string archivePath = Path.Combine(workspace, "update.zip");
            string scriptPath = Path.Combine(workspace, "install.ps1");

            // Download Update
            using (HttpClient client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
            using (HttpResponseMessage response = await client.GetAsync(releaseUrl, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                using (Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (FileStream output = File.Create(archivePath))
                {
                    await input.CopyToAsync(output, 81920, cancellationToken).ConfigureAwait(false);
                }
            }

            // Extract Powershell Script
            using (Stream script = typeof(UpdateInstaller).Assembly.GetManifestResourceStream("User.ActiveBeltTensioner.ApplyUpdate.ps1"))
            {
                if (script == null)
                {
                    throw new InvalidOperationException("The Powershell script could not be found");
                }
                using (FileStream output = File.Create(scriptPath))
                {
                    script.CopyTo(output);
                }
            }

            // Execute Powershell Script
            cancellationToken.ThrowIfCancellationRequested();
            using (Process current = Process.GetCurrentProcess())
            {
                string executable = current.MainModule.FileName;
                string installDirectory = Path.GetDirectoryName(executable);
                if (!string.Equals(installDirectory, Path.GetDirectoryName(typeof(UpdateInstaller).Assembly.Location), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("The plugin is not located within the SimHub installation directory");
                }

                string arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File " + Quote(scriptPath) +
                    " -ParentId " + current.Id + " -ParentStartTicks " + current.StartTime.ToUniversalTime().Ticks +
                    " -Executable " + Quote(executable) + " -Archive " + Quote(archivePath) + " -Workspace " + Quote(workspace);
                string powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                
                using (Process helper = Process.Start(new ProcessStartInfo(powerShell, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = installDirectory
                }))
                {
                    if (helper == null)
                    {
                        throw new InvalidOperationException("The powershell script could not be started");
                    }

                    string ready = Path.Combine(workspace, "ready");

                    for (int attempt = 0; attempt < 300 && !File.Exists(ready); attempt++)
                    {
                        if (helper.HasExited)
                        {
                            throw new InvalidOperationException("The powershell script exited prematurely");
                        }

                        await Task.Delay(100).ConfigureAwait(false);
                    }

                    if (!File.Exists(ready))
                    {
                        if (!helper.HasExited)
                        {
                            helper.Kill();
                        }

                        throw new TimeoutException("The powershell script did not become ready in the expected time");
                    }
                }
            }
        }

        private static string Quote(string value)
        {
            return "\"" + value.TrimEnd('\\') + "\"";
        }
    }
}
