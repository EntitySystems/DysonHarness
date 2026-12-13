// Tells DysonDesktopPresence (C46) whether this Dyson window is in use: visible and focused.
// Changes report at once; while active, a heartbeat re-reports true so the engine's TTL stays fresh.
let state = null;

export function start(dotNetRef, heartbeatMs) {
    stop();
    let active = null;
    const report = value => {
        active = value;
        // A lost circuit rejects the call; the engine TTL covers it.
        dotNetRef.invokeMethodAsync('Report', value).catch(() => {});
    };
    // Reports every change, and true again on each call while active (the heartbeat).
    const update = () => {
        const now = document.visibilityState === 'visible' && document.hasFocus();
        if (now || now !== active) report(now);
    };
    // Deferred: document.hasFocus() can still be stale inside a focus/blur handler.
    const onChange = () => setTimeout(update);
    const onHide = () => { if (active !== false) report(false); };
    window.addEventListener('focus', onChange);
    window.addEventListener('blur', onChange);
    document.addEventListener('visibilitychange', onChange);
    window.addEventListener('pagehide', onHide);
    state = { onChange, onHide, timer: setInterval(update, heartbeatMs) };
    update();
}

export function stop() {
    if (!state) return;
    window.removeEventListener('focus', state.onChange);
    window.removeEventListener('blur', state.onChange);
    document.removeEventListener('visibilitychange', state.onChange);
    window.removeEventListener('pagehide', state.onHide);
    clearInterval(state.timer);
    state = null;
}
