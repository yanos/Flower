const is_browser = typeof window != "undefined";
if (!is_browser) throw new Error(`Expected to be running in a browser`);

const status = document.getElementById("splash-status");
const retry = document.getElementById("splash-retry");

// Until the app draws itself, this page is all there is to say what went
// wrong: without it a failed download looks like one that never ends.
function fail(error, message) {
    console.error(error);
    if (status)
        status.textContent = message;
    if (retry) {
        retry.hidden = false;
        retry.onclick = () => location.reload();
    }
}

// Nothing for the first second, which is all a cached copy takes.
let progress = "Loading…";
let showsProgress = false;
const progressTimer = setTimeout(() => {
    showsProgress = true;
    if (status && !status.textContent)
        status.textContent = progress;
}, 1000);

let dotnetRuntime;
try {
    if (typeof WebAssembly === "undefined")
        throw new Error("No WebAssembly");
    // Imported here rather than at the top, where a failure would stop this
    // file before it could say so.
    const { dotnet } = await import('./_framework/dotnet.js');
    dotnetRuntime = await dotnet
        .withDiagnosticTracing(false)
        .withApplicationArgumentsFromQuery()
        .withModuleConfig({
            onDownloadResourceProgress: (loaded, total) => {
                progress = total > 0 ? `Loading… ${Math.min(100, Math.floor(loaded / total * 100))}%` : "Loading…";
                if (showsProgress && status)
                    status.textContent = progress;
            },
        })
        .create();
} catch (error) {
    clearTimeout(progressTimer);
    fail(error, typeof WebAssembly === "undefined"
        ? "This browser can't run Flower. Update it, or open this page in another one."
        : "Flower couldn't be loaded. Check your connection to the server, then try again.");
    throw error;
}
clearTimeout(progressTimer);

const config = dotnetRuntime.getConfig();

// The splash div is an opaque, full-viewport white overlay - Avalonia renders
// its canvas underneath it, so leaving it up looks exactly like "the app never
// started". Nothing in the runtime closes it for us, so watch #out for the
// canvas Avalonia inserts and hide the splash the moment it appears.
const splash = document.querySelector(".avalonia-splash");
if (splash) {
    const host = document.getElementById("out");
    const closeWhenReady = () => {
        if (!host?.querySelector("canvas"))
            return false;
        splash.classList.add("splash-close");
        // Avalonia attaches and lays out, but does not present its first frame
        // until the surface is invalidated - so the canvas sits blank
        // (transparent, i.e. page-white) until the first real resize. That is
        // why opening DevTools "fixed" it: the viewport genuinely changed size.
        //
        // A synthetic resize event is not enough. Avalonia observes the host
        // with a ResizeObserver, which fires on actual box changes only and
        // ignores dispatched events. So briefly perturb the real height by a
        // pixel and restore it on the next frame - two genuine observer
        // callbacks, the second one landing back at the correct size.
        if (host) {
            const restore = host.style.height;
            host.style.height = "calc(100% - 1px)";
            requestAnimationFrame(() => {
                host.style.height = restore;
            });
        }
        return true;
    };
    if (!closeWhenReady()) {
        const observer = new MutationObserver(() => {
            if (closeWhenReady())
                observer.disconnect();
        });
        observer.observe(host ?? document.body, { childList: true, subtree: true });
    }
}

try {
    await dotnetRuntime.runMain(config.mainAssemblyName, [globalThis.location.href]);
} catch (error) {
    fail(error, "Flower couldn't start. Try again, or tell the server's owner if it keeps happening.");
    throw error;
}
