// 給 Blazor 元件呼叫的小工具：捲動、輸入框行為。其餘互動都在 C# 端完成。
window.llmRag = {
    scrollToBottom(el) {
        if (el) el.scrollTop = el.scrollHeight;
    },

    isNearBottom(el) {
        return !el || el.scrollHeight - el.scrollTop - el.clientHeight < 120;
    },

    // 聊天輸入框：Enter 送出、Shift+Enter 換行；中文輸入法選字時按 Enter 不算送出；高度隨內容增長
    attachInput(el, dotNetRef) {
        if (!el) return;
        const fit = () => {
            el.style.height = "auto";
            el.style.height = Math.min(el.scrollHeight, 168) + "px";
        };
        el.addEventListener("input", fit);
        el.addEventListener("keydown", (e) => {
            if (e.key === "Enter" && !e.shiftKey && !e.isComposing && e.keyCode !== 229) {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("SendFromKeyboard");
            }
        });
    },

    takeInputValue(el) {
        if (!el) return "";
        const value = el.value;
        el.value = "";
        el.style.height = "auto";
        return value;
    },

    focus(el) {
        if (el) el.focus();
    },
};

// Markdown 內容裡的連結一律在新分頁開啟，避免離開目前的 Blazor 連線
document.addEventListener("click", (e) => {
    const link = e.target instanceof Element ? e.target.closest(".md a") : null;
    if (link) {
        link.target = "_blank";
        link.rel = "noopener noreferrer";
    }
});
