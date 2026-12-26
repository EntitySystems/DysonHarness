// Plays the Meta notify sound only while the Dyson window is in the background (hidden or unfocused).
let audio = null;

export function playIfBackground(url) {
    if (document.visibilityState === 'visible' && document.hasFocus()) return;
    if (!audio) {
        audio = new Audio(url);
        audio.preload = 'auto';
    }
    audio.currentTime = 0;
    // Autoplay rejection or a missing audio device is not an error worth surfacing.
    audio.play().catch(() => {});
}
