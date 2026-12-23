using System;
using System.Collections.Generic;
using System.IO;
using Flower.Importer;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flower.Tests.MusicLibrary.Import;

public class MusicAppExporterTests
{
    [Theory]
    [InlineData("false", true, true)]
    [InlineData("false", false, true)] // a failed export still launched it
    [InlineData("true", true, false)]
    [InlineData(null, true, false)] // unknown: leave it alone
    public void Music_app_is_quit_last_and_only_when_it_was_closed_before(string? running, bool exports, bool quits)
    {
        var path = Path.Combine(Path.GetTempPath(), $"music-export-{Guid.NewGuid():N}.xml");
        var scripts = new List<string>();
        var exporter = new MusicAppExporter(NullLogger.Instance, (script, _) =>
        {
            scripts.Add(script);
            if (script == MusicAppExporter.IsRunningScript)
                return running;
            if (script == MusicAppExporter.QuitScript)
                return "";
            if (!exports)
                return null;
            File.WriteAllText(path, "");
            return "";
        });

        try
        {
            Assert.Equal(exports, exporter.TryExport(path));
            Assert.Equal(quits ? 3 : 2, scripts.Count);
            Assert.Equal(quits, scripts[^1] == MusicAppExporter.QuitScript);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
