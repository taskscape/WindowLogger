using WindowAnalyser;
using WindowLogger.Shared.Configuration;

namespace WindowLogger.Tests;

public sealed class ConfigurationLoaderTests
{
    [Test]
    public void Rules_save_preserves_the_previous_configuration_when_publication_is_blocked()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-rules-").FullName;
        try
        {
            string path = Path.Combine(directory, "rules.json");
            var original = new AppSettings { Applications = [new() { Name = "Original", Include = ["editor"] }] };
            var updated = new AppSettings { Applications = [new() { Name = "Updated", Include = ["editor"] }] };
            AppSettingsJson.Save(path, original);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Catch(() => AppSettingsJson.Save(path, updated));
                Assert.That(ConfigurationLoader.Load(path).Applications.Single().Name, Is.EqualTo("Original"));
                Assert.That(Directory.GetFiles(directory), Is.EqualTo(new[] { path }));
            }
            AppSettingsJson.Save(path, updated);
            Assert.That(ConfigurationLoader.Load(path).Applications.Single().Name, Is.EqualTo("Updated"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Malformed_configuration_fails_instead_of_using_empty_settings()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{not-json");
            Assert.That(() => ConfigurationLoader.Load(path), Throws.TypeOf<InvalidDataException>());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
