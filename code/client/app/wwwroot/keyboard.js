// 浏览器负责即时记录键状态。场景连接一次只采样并发送一个方向。
window.tgameKeyboard = function (owner, version) {
    const held = new Set();
    const directions = new Map([["KeyW", 1], ["KeyA", 2], ["KeyS", 3], ["KeyD", 4]]);
    const listeners = new AbortController();
    const options = { signal: listeners.signal };
    let interacting = false;
    let ePressed = false;
    const clear = () => {
        held.clear();
        ePressed = false;
    };

    window.addEventListener("keydown", event => {
        if (event.code === "KeyE") {
            if (event.repeat || ePressed || interacting || event.isComposing ||
                event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey ||
                document.hidden || !document.hasFocus()) {
                return;
            }
            // 焦点在聊天、表单或其他面板内时，把按键留给该控件。
            const focus = document.activeElement;
            if (focus && focus !== document.body && focus !== document.documentElement &&
                !focus.matches(".field.yard, .field .actor-target, .field .portal, .field [data-farm-point], .field [data-yard-plot], .target-actions [data-fishing-action]")) {
                return;
            }
            if (event.target.closest?.("input, textarea, select, [contenteditable]:not([contenteditable=false])")) {
                return;
            }
            event.preventDefault();
            ePressed = true;
            interacting = true;
            owner.invokeMethodAsync("InteractNearbyAsync", version).catch(() => {
                if (!listeners.signal.aborted) {
                    console.error("附近交互调用失败。");
                }
            }).finally(() => { interacting = false; });
            return;
        }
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
    window.addEventListener("keyup", event => {
        held.delete(event.code);
        if (event.code === "KeyE") {
            ePressed = false;
        }
    }, options);
    document.addEventListener("focusin", clear, options);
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
