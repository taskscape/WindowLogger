using System.Reflection;
using System.Threading;
using System.Windows.Controls;
using WindowLogger.Shared.Configuration;
using WindowLoggerConfigGui;

namespace WindowLogger.Tests;

public sealed class ConfigurationDraftUpdaterTests
{
    [Test]
    public void Pending_application_edit_is_applied_before_serialization()
    {
        var settings = new AppSettings
        {
            Applications =
            [
                new ApplicationDefinition
                {
                    Name = "Old name",
                    Include = ["old.exe"]
                }
            ]
        };

        bool changed = ConfigurationDraftUpdater.ApplyApplication(
            settings,
            0,
            "New name",
            ["new.exe"],
            []);
        string json = AppSettingsJson.Serialize(settings);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(settings.Applications[0].Name, Is.EqualTo("New name"));
            Assert.That(json, Does.Contain("New name"));
            Assert.That(json, Does.Contain("new.exe"));
            Assert.That(json, Does.Not.Contain("Old name"));
        });
    }

    [TestCase(0, 1)]
    [TestCase(1, -1)]
    [Apartment(ApartmentState.STA)]
    public void Moving_a_rule_preserves_pending_fields_when_saved(int index, int direction)
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-config-").FullName;
        try
        {
            string path = Path.Combine(directory, "config.json");
            File.WriteAllText(path, """
                {"Applications":[{"Name":"First","Include":["first.exe"]},{"Name":"Second","Include":["second.exe"]}]}
                """);
            var window = new MainWindow();
            try
            {
                Invoke("LoadConfig", path);
                ((ListBox)window.FindName("ApplicationsList")).SelectedIndex = index;
                ((TextBox)window.FindName("AppNameText")).Text = "Renamed";
                ((TextBox)window.FindName("AppIncludeText")).Text = "changed.exe";
                Invoke("MoveApplication", direction);
                Invoke("SaveConfigToPath", path);
            }
            finally
            {
                window.Close();
            }

            var applications = AppSettingsJson.Deserialize(File.ReadAllText(path)).Applications;
            Assert.Multiple(() =>
            {
                Assert.That(applications[index + direction].Name, Is.EqualTo("Renamed"));
                Assert.That(applications[index + direction].Include, Is.EqualTo(new[] { "changed.exe" }));
            });

            void Invoke(string name, params object[] arguments) =>
                typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, arguments);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
