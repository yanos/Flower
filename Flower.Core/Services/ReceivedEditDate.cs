using System;

namespace Flower.Services;

// The date a server gives an edit a device sent it, tags and covers alike:
// the one sent, but never later than the server's now. An edit from a device
// whose clock is ahead would otherwise beat every edit made before that time
// came, by devices that had not heard of it (UF-40, UF-63). The server tells
// the sender, which dates its own copy the same.
public static class ReceivedEditDate
{
    public static DateTimeOffset Of(DateTimeOffset sent, DateTimeOffset now) => sent > now ? now : sent;
}
