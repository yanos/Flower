using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Flower.Importer;

// TagLib picks its parser from a file's name, and knows no .alac, which is the
// same MP4 as .m4a under another name. Flower takes such a song everywhere
// (AudioFormats), so without this it was taken in and then never read
// (UF-52). Set up as the assembly loads, ahead of the first song read.
internal static class TagLibFileTypes
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "TagLib's file types are process-wide, and every read needs them.")]
    internal static void Register() =>
        TagLib.File.AddFileTypeResolver((abstraction, mimeType, style) =>
            mimeType == "taglib/alac" ? new TagLib.Mpeg4.File(abstraction, style) : null);
}
