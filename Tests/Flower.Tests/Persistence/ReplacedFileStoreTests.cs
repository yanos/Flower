using System;
using System.IO;

using Flower.Models;
using Flower.Persistence.Sql;
using Flower.Tests.TestSupport;

namespace Flower.Tests.Persistence;

public sealed class ReplacedFileStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("flower-replaced-store").FullName;

    public void Dispose() => TempDirectory.DeleteWhenReleased(_folder);

    [Fact]
    public void A_file_set_aside_is_still_listed_after_a_restart_until_it_is_dealt_with()
    {
        var db = new FlowerDb(Path.Combine(_folder, "flower.db"));
        SqliteMigrations.Apply(db);
        var repository = new TrackRepository(db);
        var file = new ReplacedFile("/music/.flower-replaced/a.mp3", Guid.NewGuid(), "/music/a.mp3", "A", "MP3 192 kbps", DateTimeOffset.UtcNow);
        new Library([], Microsoft.Extensions.Logging.Abstractions.NullLogger<Library>.Instance, replacedFileStore: repository)
            .RememberReplacedFile(file);

        var restarted = new Library([], Microsoft.Extensions.Logging.Abstractions.NullLogger<Library>.Instance, replacedFileStore: repository);
        Assert.Equal([file], restarted.ReplacedFiles);

        restarted.ForgetReplacedFiles([file.Path]);
        Assert.Empty(repository.LoadReplacedFiles());
    }
}
