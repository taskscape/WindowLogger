using System.Diagnostics;
using System.Text;
using ClosedXML.Excel;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Configuration;

namespace WindowLogger.Tests;

public sealed class AnalyserCliTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Report_uses_the_explicit_configuration_from_a_file_or_from_the_control_center(bool standardInput)
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-report-").FullName;
        try
        {
            string input = Path.Combine(directory, "activity.csv");
            string workbook = Path.Combine(directory, "report.xlsx");
            string config = Path.Combine(directory, "custom settings.json");
            DateTime timestamp = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            ActivityCsv.Write(input,
            [
                ActivityRecord.Create(timestamp, "Editor [custom.exe]", "Active"),
                ActivityRecord.Create(timestamp.AddMinutes(15), "", "SessionEnd")
            ]);
            var settings = new AppSettings
            {
                Applications = [new ApplicationDefinition { Name = "Tłumaczenia", Include = ["custom.exe"] }]
            };
            string json = AppSettingsJson.Serialize(settings);
            File.WriteAllText(config, json);

            string testOutput = TestContext.CurrentContext.TestDirectory;
            var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardInput = standardInput,
                StandardInputEncoding = standardInput ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) : null
            };
            foreach (string argument in new[]
            {
                "exec", "--runtimeconfig", Path.Combine(testOutput, "WindowLogger.Tests.runtimeconfig.json"),
                "--depsfile", Path.Combine(testOutput, "WindowLogger.Tests.deps.json"),
                Path.Combine(testOutput, "WindowAnalyser.dll"), input, workbook, "--config", standardInput ? "-" : config
            })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(startInfo)!;
            try
            {
                Task<string> errors = process.StandardError.ReadToEndAsync();
                if (standardInput)
                {
                    await using StreamWriter writer = process.StandardInput;
                    await writer.WriteAsync(json);
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await process.WaitForExitAsync(timeout.Token);
                Assert.That(process.ExitCode, Is.Zero, await errors);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }

            using var report = new XLWorkbook(workbook);
            Assert.That(report.Worksheet("Applications").Cell(2, 1).GetString(), Is.EqualTo("Tłumaczenia"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
