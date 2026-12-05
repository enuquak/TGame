// 浏览器负责即时记录键状态。场景连接一次只采样并发送一个方向。
window.tgameKeyboard = function () {
    const held = new Set();
    const directions = new Map([["KeyW", 1], ["KeyA", 2], ["KeyS", 3], ["KeyD", 4]]);
    const listeners = new AbortController();
    const options = { signal: listeners.signal };
    const clear = () => held.clear();

    window.addEventListener("keydown", event => {
        if (!directions.has(event.code) ||
            event.ctrlKey || event.altKey || event.metaKey ||
            event.target.closest?.("input, textarea, select, [contenteditable=true]")) {
            return;
        }

        event.preventDefault();
        if (!event.repeat) {
            held.add(event.code);
        }
    }, options);
    window.addEventListener("keyup", event => held.delete(event.code), options);
    window.addEventListener("blur", clear, options);
    window.addEventListener("pagehide", clear, options);
    document.addEventListener("visibilitychange", () => {
        if (document.hidden) {
            clear();
        }
    }, options);

    return {
        read() {
            // 同时按键取最后按下且仍按住的方向，松开后回到前一个方向。
            let direction = 0;
            for (const key of held) {
                direction = directions.get(key);
            }
            return direction;
        },
        clear,
        stop() {
            clear();
            listeners.abort();
        }
    };
};
