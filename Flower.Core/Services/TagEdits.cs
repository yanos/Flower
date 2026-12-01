using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flower.Services;

// When each of a song's tags was last edited by a person, on any device. A tag
// nobody has edited has no date, and is older than any edit. Dated one by one
// so that two devices editing different tags of one song both get their way.
//
// Immutable. Stored, and sent with the catalog, as "fields@utcTicks;...".
[JsonConverter(typeof(TagEditsJsonConverter))]
public sealed class TagEdits : IEquatable<TagEdits>
{
    public static readonly TagEdits None = new([]);

    // Oldest first, one entry per date, no field in two of them.
    private readonly (TrackTagFieldSet Fields, DateTimeOffset At)[] _byDate;

    private TagEdits(IEnumerable<(TrackTagFieldSet Fields, DateTimeOffset At)> entries) =>
        _byDate = [.. entries
            .Where(e => e.Fields != TrackTagFieldSet.None)
            .GroupBy(e => e.At.ToUniversalTime())
            .Select(g => (g.Aggregate(TrackTagFieldSet.None, (all, e) => all | e.Fields), g.Key))
            .OrderBy(e => e.Key)];

    public static TagEdits Of(TrackTagFieldSet fields, DateTimeOffset at) => new([(fields, at)]);

    public IReadOnlyList<(TrackTagFieldSet Fields, DateTimeOffset At)> ByDate => _byDate;

    public TrackTagFieldSet Fields => _byDate.Aggregate(TrackTagFieldSet.None, (all, e) => all | e.Fields);

    public DateTimeOffset? Latest => _byDate.Length == 0 ? null : _byDate[^1].At;

    // For one field.
    public DateTimeOffset? At(TrackTagFieldSet field)
    {
        foreach (var (fields, at) in _byDate)
        {
            if ((fields & field) != 0)
                return at;
        }

        return null;
    }

    public TagEdits Only(TrackTagFieldSet fields) => new(_byDate.Select(e => (e.Fields & fields, e.At)));

    // These fields dated this, whatever they were dated before.
    public TagEdits With(TrackTagFieldSet fields, DateTimeOffset at) =>
        new(_byDate.Select(e => (e.Fields & ~fields, e.At)).Append((fields, at)));

    public TagEdits With(TagEdits dates) => dates._byDate.Aggregate(this, (all, e) => all.With(e.Fields, e.At));

    // The newer date of each field.
    public TagEdits Newest(TagEdits other) => With(other.Only(other.NewerThan(this)));

    // Which fields were edited here after they were there, if they were there.
    public TrackTagFieldSet NewerThan(TagEdits other) => Where((at, theirs) => theirs is not { } t || at > t, other);

    public TrackTagFieldSet DatedOtherThan(TagEdits other) => Where((at, theirs) => at != theirs, other);

    private TrackTagFieldSet Where(Func<DateTimeOffset, DateTimeOffset?, bool> test, TagEdits other)
    {
        var found = TrackTagFieldSet.None;
        foreach (var (fields, at) in _byDate)
        {
            for (var rest = (uint)fields; rest != 0; rest &= rest - 1)
            {
                var field = (TrackTagFieldSet)(rest & (~rest + 1));
                if (test(at, other.At(field)))
                    found |= field;
            }
        }

        return found;
    }

    public override string ToString() => string.Join(';', _byDate.Select(e =>
        string.Create(CultureInfo.InvariantCulture, $"{(uint)e.Fields}@{e.At.UtcTicks}")));

    // Anything that is not one of these is none.
    public static TagEdits Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return None;

        var entries = new List<(TrackTagFieldSet, DateTimeOffset)>();
        foreach (var part in text.Split(';'))
        {
            if (part.Split('@') is not [var fields, var ticks]
                || !uint.TryParse(fields, NumberStyles.None, CultureInfo.InvariantCulture, out var set)
                || !long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                || at > DateTimeOffset.MaxValue.UtcTicks)
            {
                return None;
            }

            entries.Add(((TrackTagFieldSet)set & TrackTagFieldSet.All, new DateTimeOffset(at, TimeSpan.Zero)));
        }

        // With, so that a field named twice still has one date.
        return entries.OrderBy(e => e.Item2).Aggregate(None, (all, e) => all.With(e.Item1, e.Item2));
    }

    public bool Equals(TagEdits? other) => other is not null && _byDate.AsSpan().SequenceEqual(other._byDate);

    public override bool Equals(object? obj) => Equals(obj as TagEdits);

    public override int GetHashCode() => _byDate.Aggregate(0, HashCode.Combine);

    public static bool operator ==(TagEdits? a, TagEdits? b) => a is null ? b is null : a.Equals(b);

    public static bool operator !=(TagEdits? a, TagEdits? b) => !(a == b);
}

public sealed class TagEditsJsonConverter : JsonConverter<TagEdits>
{
    public override TagEdits Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        TagEdits.Parse(reader.GetString());

    public override void Write(Utf8JsonWriter writer, TagEdits value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
