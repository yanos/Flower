using System;
using System.Net.Http;

namespace Flower.Services;

// What to make of a request to the server that threw.
//
// HttpClient reports its own timeout as a TaskCanceledException, so catching
// "anything but OperationCanceledException" lets a server that is merely slow
// straight through. IsCancelled is the test that does not.
public static class ServerFailure
{
    public const string Unreachable = "Could not reach that server.";

    // The caller gave up on it, which is nothing to report.
    public static bool IsCancelled(Exception ex) => ex is OperationCanceledException && !IsTimeout(ex);

    public static bool IsTimeout(Exception ex) => ex is OperationCanceledException { InnerException: TimeoutException };

    // The server's own words where it gave any (ServerAdminException); the
    // network's name for a dropped connection helps nobody.
    public static string Describe(Exception ex) =>
        ex is HttpRequestException || IsTimeout(ex) ? Unreachable : ex.Message;
}
