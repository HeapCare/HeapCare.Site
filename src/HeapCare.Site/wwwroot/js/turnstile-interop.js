window.heapcareTurnstile = (function () {
    const widgets = new Map();

    function render(elementId, siteKey, dotNetRef) {
        const container = document.getElementById(elementId);
        if (!container) return null;

        const attemptRender = () => {
            if (!window.turnstile || typeof window.turnstile.render !== "function") {
                return false;
            }
            const widgetId = window.turnstile.render(container, {
                sitekey: siteKey,
                callback: (token) => {
                    dotNetRef.invokeMethodAsync("OnTurnstileToken", token);
                },
                "expired-callback": () => {
                    dotNetRef.invokeMethodAsync("OnTurnstileExpired");
                },
                "error-callback": () => {
                    dotNetRef.invokeMethodAsync("OnTurnstileError");
                }
            });
            widgets.set(elementId, widgetId);
            return true;
        };

        if (!attemptRender()) {
            let tries = 0;
            const timer = setInterval(() => {
                tries++;
                if (attemptRender() || tries >= 25) {
                    clearInterval(timer);
                    if (tries >= 25) {
                        dotNetRef.invokeMethodAsync("OnTurnstileError");
                    }
                }
            }, 200);
        }
        return elementId;
    }

    function reset(elementId) {
        const widgetId = widgets.get(elementId);
        if (window.turnstile && widgetId !== undefined) {
            try {
                window.turnstile.reset(widgetId);
            } catch {
                // Safe no-op if widget was already removed.
            }
        }
    }

    function remove(elementId) {
        const widgetId = widgets.get(elementId);
        if (window.turnstile && widgetId !== undefined) {
            try {
                window.turnstile.remove(widgetId);
            } catch {
                // Safe no-op.
            }
            widgets.delete(elementId);
        }
    }

    return { render, reset, remove };
})();
