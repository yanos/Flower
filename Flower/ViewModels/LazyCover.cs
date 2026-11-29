using System;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Media.Imaging;

using Flower.Services;

namespace Flower.ViewModels;

// One cover a row shows, loaded the first time it is read and again once it
// is let go (ShownArt) or replaced (AlbumArtLoader.CacheGeneration). A row
// holds two: its song's own, and the one its album run is drawn with.
internal sealed class LazyCover(Func<Task<Bitmap?>> load, AlbumArtLoader.IShowsAlbumArt holder, Action changed)
{
    private ShownArt _art;
    private int _state; // 0=idle, 1=loading, 2=done
    // Bumped by Reset so a load already in flight for the previous song drops
    // its result rather than publishing it and parking at "done".
    private int _generation;
    // The CacheGeneration the published bitmap was loaded under.
    private int _cacheGeneration;

    public bool IsStale =>
        Volatile.Read(ref _state) == 2 && Volatile.Read(ref _cacheGeneration) != AlbumArtLoader.CacheGeneration;

    // A replaced cover goes back to idle rather than null, so the old one
    // keeps painting until the new one arrives.
    public Bitmap? Read()
    {
        if (IsStale)
        {
            Interlocked.Increment(ref _generation);
            Interlocked.Exchange(ref _state, 0);
        }

        if (Volatile.Read(ref _state) == 2 && _art.LetGo)
            Interlocked.Exchange(ref _state, 0);

        if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
            _ = LoadAsync();
        return _art.Bitmap;
    }

    // Idle rather than a reload: nothing may read this cover again, and the
    // read is what decides that.
    public void Reset()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _state, 0);
        Publish(null);
    }

    private async Task LoadAsync()
    {
        var generation = Volatile.Read(ref _generation);
        // Read before the load: an invalidation landing while it is in flight
        // must leave the published bitmap looking stale.
        var cacheGeneration = AlbumArtLoader.CacheGeneration;
        var bmp = await load();
        if (Volatile.Read(ref _generation) != generation)
            return;
        Volatile.Write(ref _cacheGeneration, cacheGeneration);
        Interlocked.Exchange(ref _state, 2);
        Publish(bmp);
        AlbumArtLoader.Shown(holder);
    }

    private void Publish(Bitmap? bmp)
    {
        _art.Hold(bmp);
        changed();
    }
}
