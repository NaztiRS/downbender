(() => {
  "use strict";

  const root = document.documentElement;
  const status = document.getElementById("copy-status");

  /* ---------------- Copy buttons ---------------- */

  async function copyText(value) {
    try {
      await navigator.clipboard.writeText(value);
      return true;
    } catch {
      const field = document.createElement("textarea");
      field.value = value;
      field.setAttribute("readonly", "");
      field.style.position = "fixed";
      field.style.opacity = "0";
      document.body.append(field);
      field.select();
      const copied = document.execCommand("copy");
      field.remove();
      return copied;
    }
  }

  document.querySelectorAll("[data-copy]").forEach((button) => {
    button.addEventListener("click", async () => {
      const original = button.textContent;
      const copied = await copyText(button.dataset.copy || "");

      button.textContent = copied ? "Copied ✓" : "Try again";
      button.classList.toggle("is-copied", copied);
      if (status) {
        status.textContent = copied
          ? "Copied to the clipboard."
          : "The text could not be copied.";
      }

      window.setTimeout(() => {
        button.textContent = original;
        button.classList.remove("is-copied");
      }, 1800);
    });
  });

  /* ---------------- Downloads per system ---------------- */

  // The <head> script already chose the system (html[data-platform]) before the first
  // paint; it stays unset on anything that is not Windows, a Mac or Linux. Each download
  // URL lives once, in its install panel: #macos-download, #windows-download and
  // #linux-download. [data-download="windows"] and [data-download="linux"] links point
  // at their install steps without JS;
  // here they get the file itself. "auto" = the visitor's system; with no known system
  // it keeps pointing at #install, where both guides are.
  const platform = root.dataset.platform || "";
  const names = { macos: "macOS", windows: "Windows", linux: "Linux" };
  const sources = {
    macos: document.getElementById("macos-download"),
    windows: document.getElementById("windows-download"),
    linux: document.getElementById("linux-download"),
  };

  document.querySelectorAll("[data-download]").forEach((link) => {
    const auto = link.dataset.download === "auto";
    const os = auto ? platform : link.dataset.download;
    const source = sources[os];
    if (!source || source === link) return;
    link.href = source.href;
    if (auto) link.setAttribute("aria-label", `Download Downbender for ${names[os]}`);
  });

  /* ---------------- Install tabs: macOS | Windows | Linux ---------------- */

  // CSS shows the panel named by html[data-install]; this keeps ARIA and focus in step.
  const tabs = Array.from(document.querySelectorAll('[role="tab"][data-os]'));
  const panels = new Map(tabs.map((tab) => [tab.dataset.os, document.getElementById(tab.getAttribute("aria-controls"))]));

  function selectSystem(os, focus) {
    if (!panels.has(os)) return;
    root.dataset.install = os;
    tabs.forEach((tab) => {
      const active = tab.dataset.os === os;
      tab.setAttribute("aria-selected", String(active));
      tab.tabIndex = active ? 0 : -1;
      if (active && focus) tab.focus();
    });
  }

  if (tabs.length) {
    tabs.forEach((tab) => {
      const panel = panels.get(tab.dataset.os);
      if (panel) {
        panel.setAttribute("role", "tabpanel");
        panel.setAttribute("aria-labelledby", tab.id);
        panel.tabIndex = 0;
      }
      tab.addEventListener("click", () => selectSystem(tab.dataset.os, false));
      tab.addEventListener("keydown", (event) => {
        const index = tabs.indexOf(tab);
        let next = -1;
        if (event.key === "ArrowRight") next = (index + 1) % tabs.length;
        else if (event.key === "ArrowLeft") next = (index - 1 + tabs.length) % tabs.length;
        else if (event.key === "Home") next = 0;
        else if (event.key === "End") next = tabs.length - 1;
        if (next < 0) return;
        event.preventDefault();
        selectSystem(tabs[next].dataset.os, true);
      });
    });

    selectSystem(panels.has(root.dataset.install) ? root.dataset.install : "macos", false);

    // Links to #macos / #windows / #linux open that tab first, so the browser then
    // scrolls to a visible panel.
    document.querySelectorAll('a[href="#macos"], a[href="#windows"], a[href="#linux"]').forEach((link) => {
      link.addEventListener("click", () => selectSystem(link.getAttribute("href").slice(1), false));
    });
    window.addEventListener("hashchange", () => selectSystem(location.hash.slice(1), false));
  }
})();
