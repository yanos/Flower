using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Flower.Logging;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels.Settings;

// The rule the settings screen enforces for the three iTunes/Music.app switches,
// on either backend: they are only usable when the machine being configured
// actually has a Music.app library to integrate with. With none found
// the switches are disabled and the screen says why instead - see
// SettingsViewModel.HasAppleMusicFolder and the Library sections.
//
// Worth its own tests because the two failure shapes are silent ones: switches
// that look available but can never do anything (a Linux server), and switches
// that go dead with no explanation.
public class SettingsITunesGatingTests
{
    // Only LoadAsync and Capabilities matter here; everything else on the
    // interface belongs to tabs this test never touches, so the unsupported
    // throws are the honest answer rather than a stub returning empty.
    private sealed class StubBackend(SettingsCapabilities capabilities, SettingsSnapshot snapshot) : ISettingsBackend
    {
        public SettingsCapabilities Capabilities { get; } = capabilities;

        public Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult(Saved is { } saved ? snapshot with { LibraryPaths = saved.LibraryPaths } : snapshot);

        public SettingsDraft? Saved { get; private set; }
        public Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default)
        {
            Saved = draft;
            return Task.FromResult<string?>(null);
        }

        public int CountSongsUnder(string folder) => -1;

        public Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TrustedPeerRow>>([]);

        public Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default) => Task.CompletedTask;

        public Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task RescanAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemovedFileRow>>([]);

        public Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) =>
            Task.FromResult("");

        public Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) =>
            Task.FromResult("");

        public Task<LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default) =>
            Task.FromResult(new LogSlice(InMemoryLogStore.BeforeFirstSequence, []));

        public Task<IReadOnlyList<InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<InMemoryLogEntry>?>([]);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task Remote_folder_add_remove_and_rescan_detection_follow_the_servers_filesystem(bool ignoresCase, int count)
    {
        var paths = Flower.Services.PathRules.FromDto(new Flower.Services.PathPolicyDto(ignoresCase,
            [new("/music", ignoresCase)], [new("/", ignoresCase)]));
        var backend = new StubBackend(ServerCapabilities, new SettingsSnapshot { LibraryPaths = ["/music/A"], Paths = paths });
        var vm = new SettingsViewModel(backend);
        await vm.LoadAsync(TestContext.Current.CancellationToken);
        vm.AddLibraryPath("/music/a");
        Assert.Equal(count, vm.LibraryPaths.Count);
        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));
        Assert.Equal(!ignoresCase, backend.Saved!.LibraryPathsChanged);
        vm.RemoveLibraryPathCommand.Execute(vm.LibraryPaths[0]);
        Assert.Equal(count - 1, vm.LibraryPaths.Count);
        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));
        Assert.True(backend.Saved!.LibraryPathsChanged);
    }

    // A folder Flower scans without it being a library folder - a paired
    // server's - is listed with them, and cannot be removed.
    [Fact]
    public async Task Flowers_own_folders_are_listed_and_cannot_be_removed()
    {
        var backend = new StubBackend(ServerCapabilities, new SettingsSnapshot
        {
            LibraryPaths = ["/music/Local"],
            FlowersOwnFolders = ["/music/Servers/Lambda"],
        });
        var vm = new SettingsViewModel(backend);
        await vm.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["/music/Local", "/music/Servers/Lambda"], vm.LibraryPaths.Select(r => r.Path));
        vm.RemoveLibraryPathCommand.Execute(vm.LibraryPaths[1]);

        Assert.Equal(2, vm.LibraryPaths.Count);
        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));
        Assert.False(backend.Saved!.LibraryPathsChanged);
    }

    // The server's capability set (see RemoteServerSettingsBackend), which now
    // includes the iTunes switches: the machine a headless server runs on is very
    // often the Mac whose Music.app library it is meant to serve.
    private static readonly SettingsCapabilities ServerCapabilities = new()
    {
        ITunesIntegration = true,
        ITunesMasterSwitch = true,
        ServerNetwork = true,
        PairingCodes = true,
        Log = true,
    };

    private static async Task<SettingsViewModel> LoadAsync(SettingsCapabilities capabilities, SettingsSnapshot snapshot)
    {
        var viewModel = new SettingsViewModel(new StubBackend(capabilities, snapshot));
        await viewModel.LoadAsync();
        return viewModel;
    }

    [Fact]
    public async Task All_three_switches_are_usable_when_a_music_folder_was_found()
    {
        var viewModel = await LoadAsync(ServerCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = "/Users/x/Music/Music/Media.localized",
            HasMusicAppLibrary = true,
            IntegrateWithITunes = true,
            SyncPlayCountFromITunes = true,
            SyncDateAddedFromITunes = true,
        });

        Assert.True(viewModel.HasAppleMusicFolder);
        Assert.True(viewModel.CanIntegrateWithITunes);
        Assert.True(viewModel.CanSyncFromITunes);
        Assert.False(viewModel.ShowsITunesUnavailable);
        Assert.True(viewModel.IntegrateWithITunes);
        Assert.True(viewModel.SyncPlayCountFromITunes);
        Assert.True(viewModel.SyncDateAddedFromITunes);
    }

    [Fact]
    public async Task No_music_folder_disables_all_three_and_explains_why()
    {
        var viewModel = await LoadAsync(ServerCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = null,
            IntegrateWithITunes = true,
            SyncPlayCountFromITunes = true,
            SyncDateAddedFromITunes = true,
        });

        Assert.False(viewModel.HasAppleMusicFolder);
        Assert.False(viewModel.CanIntegrateWithITunes);
        Assert.False(viewModel.CanSyncFromITunes);
        Assert.True(viewModel.ShowsITunesUnavailable);
        Assert.Contains("server", viewModel.ITunesUnavailableMessage, StringComparison.OrdinalIgnoreCase);
    }

    // The message names the machine it is talking about, and for the app that is
    // this device rather than a server - the same panel renders both.
    [Fact]
    public async Task The_apps_own_message_names_this_device_rather_than_a_server()
    {
        var viewModel = await LoadAsync(
            new SettingsCapabilities { ITunesIntegration = true, PairedServerPicker = true, ThemePicker = true },
            new SettingsSnapshot { AppleMusicFolder = null });

        Assert.True(viewModel.ShowsITunesUnavailable);
        Assert.Contains("this device", viewModel.ITunesUnavailableMessage, StringComparison.OrdinalIgnoreCase);
    }

    // The two per-track imports still follow the master switch when a folder was
    // found - turning the integration off takes them with it, without clearing
    // their own remembered values.
    [Fact]
    public async Task Turning_the_master_switch_off_disables_the_two_imports_without_unchecking_them()
    {
        var viewModel = await LoadAsync(ServerCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = "/Users/x/Music/Music/Media.localized",
            HasMusicAppLibrary = true,
            IntegrateWithITunes = true,
            SyncPlayCountFromITunes = true,
            SyncDateAddedFromITunes = true,
        });

        viewModel.IntegrateWithITunes = false;

        Assert.False(viewModel.CanSyncFromITunes);
        Assert.True(viewModel.SyncPlayCountFromITunes);
        Assert.True(viewModel.SyncDateAddedFromITunes);
        Assert.False(viewModel.ShowsITunesUnavailable);
    }

    // Turning the master switch on is what puts Music.app's own media folder
    // into the library-folder list, on the server exactly as in the app - see
    // SettingsViewModel.ApplyAppleMusicFolder.
    [Fact]
    public async Task The_master_switch_adds_the_music_folder_as_a_library_path()
    {
        const string folder = "/Users/x/Music/Music/Media.localized";
        var viewModel = await LoadAsync(ServerCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = folder,
            HasMusicAppLibrary = true,
            LibraryPaths = ["/music"],
            IntegrateWithITunes = false,
        });

        viewModel.IntegrateWithITunes = true;

        Assert.Contains(viewModel.LibraryPaths, row => row.Path == folder);
    }

    // ...and turning it back off leaves that folder exactly where it is. This is
    // the whole point of the switch not owning the folder: unchecking it used to
    // remove the folder, and for a library that is Music.app's folder and
    // nothing else that meant declining two metadata imports silently emptied
    // the library (a scan of no folders finds nothing - see Importer.Import).
    // Removing the folder is Remove Folder's job.
    [Fact]
    public async Task Turning_the_master_switch_off_leaves_the_music_folder_in_the_library()
    {
        const string folder = "/Users/x/Music/Music/Media.localized";
        var viewModel = await LoadAsync(ServerCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = folder,
            HasMusicAppLibrary = true,
            LibraryPaths = ["/music", folder],
            IntegrateWithITunes = true,
        });

        viewModel.IntegrateWithITunes = false;

        Assert.Contains(viewModel.LibraryPaths, row => row.Path == folder);
        Assert.Contains(viewModel.LibraryPaths, row => row.Path == "/music");
    }

    // ── The app's own settings: no master switch ──────────────────────────

    // What LocalSettingsBackend declares: the two imports, and nothing over them.
    private static readonly SettingsCapabilities AppCapabilities = new()
    {
        ITunesIntegration = true,
        ITunesMasterSwitch = false,
        PairedServerPicker = true,
        ThemePicker = true,
    };

    // The state a "Don't Add" to the first-run question leaves behind
    // (ITunesLibraryOffer.Apply): nothing taken, both imports off. Settings is
    // where that answer gets changed, so neither switch may be greyed out by it.
    [Fact]
    public async Task The_apps_two_imports_are_usable_whenever_a_music_folder_exists_even_after_a_no()
    {
        var viewModel = await LoadAsync(AppCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = "/Users/x/Music/Music/Media.localized",
            HasMusicAppLibrary = true,
            LibraryPaths = [],
            SyncPlayCountFromITunes = false,
            SyncDateAddedFromITunes = false,
        });

        Assert.True(viewModel.CanSyncFromITunes);
        Assert.False(viewModel.SyncPlayCountFromITunes);
        Assert.False(viewModel.SyncDateAddedFromITunes);
        Assert.False(viewModel.ShowsITunesUnavailable);
    }

    [Fact]
    public async Task The_apps_two_imports_are_disabled_with_no_music_folder_and_say_why()
    {
        var viewModel = await LoadAsync(AppCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = null,
            SyncPlayCountFromITunes = true,
            SyncDateAddedFromITunes = true,
        });

        Assert.False(viewModel.CanSyncFromITunes);
        Assert.True(viewModel.ShowsITunesUnavailable);
    }
    // A device paired to a server: its library folders are the server's
    // business, but an administrator's Mac still brings its Music.app history
    // to the server - which, in a container, has none to read. See
    // docs/SYNC-PLAN.md, "Music.app history from an admin device".
    private static SettingsSnapshot Paired(bool admin, bool serverImports = false) => new()
    {
        AppleMusicFolder = "/Users/x/Music/Music/Media.localized",
        HasMusicAppLibrary = true,
        SyncPlayCountFromITunes = true,
        SyncDateAddedFromITunes = true,
        IsPairedToServer = true,
        AdministersPairedServer = admin,
        PairedServerImportsMusicAppPlays = serverImports,
    };

    [Fact]
    public async Task An_administrators_paired_mac_imports_both_and_says_where_they_go()
    {
        var viewModel = await LoadAsync(AppCapabilities, Paired(admin: true));

        Assert.False(viewModel.CanManageLibrary);
        Assert.False(viewModel.CanIntegrateWithITunes);
        Assert.True(viewModel.CanSyncFromITunes);
        Assert.True(viewModel.CanSyncPlayCountFromITunes);
        Assert.True(viewModel.ShowsITunesSource);
        Assert.Contains("go to the server", viewModel.ITunesImportNote);
    }

    [Fact]
    public async Task A_guests_paired_mac_imports_nothing_and_says_why()
    {
        var viewModel = await LoadAsync(AppCapabilities, Paired(admin: false));

        Assert.False(viewModel.CanSyncFromITunes);
        Assert.False(viewModel.CanSyncPlayCountFromITunes);
        Assert.Contains("administrator", viewModel.ITunesImportNote);
    }

    // The server counts those plays itself; the Mac counting them too would
    // count them twice. Dates have an order, so both may say one.
    [Fact]
    public async Task A_server_reading_its_own_music_app_leaves_the_mac_only_dates()
    {
        var viewModel = await LoadAsync(AppCapabilities, Paired(admin: true, serverImports: true));

        Assert.True(viewModel.CanSyncFromITunes);
        Assert.False(viewModel.CanSyncPlayCountFromITunes);
        Assert.Contains("server's own Music.app", viewModel.ITunesImportNote);
    }

    [Fact]
    public async Task An_unpaired_mac_has_no_note()
    {
        var viewModel = await LoadAsync(AppCapabilities, new SettingsSnapshot
        {
            AppleMusicFolder = "/Users/x/Music/Music/Media.localized",
            HasMusicAppLibrary = true,
        });

        Assert.Null(viewModel.ITunesImportNote);
        Assert.True(viewModel.CanSyncPlayCountFromITunes);
    }
}
