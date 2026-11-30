using System;
using System.Text.Json.Serialization;

namespace Flower.Services
{
    // Which builds a desktop is offered (AppSettings.UpdateChannel), and a
    // server (FlowerServerOptions.UpdateChannel). The server's image has the
    // same three, as the `latest`, `beta` and `dev` tags; the first two by the
    // same rule (scripts/image-channels.py). The names are stored and sent.
    [JsonConverter(typeof(JsonStringEnumConverter<UpdateChannel>))]
    public enum UpdateChannel
    {
        // Releases only: v1.2.0.
        Stable,

        // Releases and betas, whichever is newer: v1.2.0 or v1.3.0-beta.1.
        // A tag with any other pre-release label (-alpha, -rc, a CI build's)
        // is offered to nobody, so one can be published to try out without
        // reaching anyone's update banner.
        Beta,

        // Every build of master whose CI run was green, as well as releases
        // and betas, whichever is newest. Dev builds have no tag of their
        // own: they are files on one fixed release (ReleaseFeed.DevTag).
        Dev,
    }

    public static class UpdateChannels
    {
        // Whether `tag` is a tagged release this channel offers. A tag that
        // is not a version at all is offered by none.
        public static bool Offers(this UpdateChannel channel, string tag)
        {
            if (!ReleaseVersion.TryGetPreRelease(tag, out var preRelease))
                return false;
            if (preRelease is null)
                return true;
            return channel != UpdateChannel.Stable && IsBeta(preRelease);
        }

        // "beta", "beta.3": the label's first identifier is the word itself,
        // so "betamax" or "rc.1-beta" is not one.
        private static bool IsBeta(string preRelease)
        {
            var first = preRelease.Split('.')[0];
            return string.Equals(first, "beta", StringComparison.OrdinalIgnoreCase);
        }
    }
}
