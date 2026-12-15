(() => {
  // Safari may inject again when website access changes; keep one detector per document.
  if (globalThis.DownbenderContentLoaded) return;
  globalThis.DownbenderContentLoaded = true;
  // In Chromium a page element with id="browser" shows up as globalThis.browser; only Safari's has a runtime.
  const extensionAPI = globalThis.browser?.runtime?.id ? globalThis.browser : chrome;
  const {
    canonicalDownloadURL,
    isYouTubeURL,
    singleVideoDownloadURL,
  } = globalThis.DownbenderURLs;
  const MIN_WIDTH = 180;
  const MIN_HEIGHT = 100;
  const ACTIVE_GRACE_MS = 1400;
  const EVALUATION_THROTTLE_MS = 180;
  const YOUTUBE_POINTER_THROTTLE_MS = 180;
  const IS_YOUTUBE_DOCUMENT = isYouTubeURL(location.href);
  const YOUTUBE_CARD_SELECTOR = [
    "ytd-rich-item-renderer",
    "ytd-video-renderer",
    "ytd-grid-video-renderer",
    "ytd-rich-grid-media",
    "ytd-compact-video-renderer",
    "ytd-reel-item-renderer",
    "ytd-playlist-video-renderer",
    "yt-lockup-view-model",
    ".yt-lockup-view-model",
  ].join(",");
  const YOUTUBE_LINK_SELECTOR = [
    "a[href*='/watch?']",
    "a[href*='/shorts/']",
    "a[href*='/live/']",
    "a[href*='youtu.be/']",
  ].join(",");
  const videos = new Set();
  const playback = new WeakMap();
  const dismissedVideos = new WeakSet();
  const dismissedTargets = new Set();

  let activeVideo = null;
  let activeVideoTarget = null;
  let overlayHost = null;
  let overlayButton = null;
  let overlayText = null;
  let overlayHovered = false;
  let pointerX = -1;
  let pointerY = -1;
  let lastEvaluation = 0;
  let evaluationTimer = null;
  let graceExpiryTimer = null;
  let youtubePointerTimer = null;
  let lastYouTubePointerLookup = 0;
  let feedbackTimer = null;
  let lastPointedYouTubeVideo = null;
  let resizeObservedVideo = null;
  const activeVideoResizeObserver = typeof ResizeObserver === "function"
    ? new ResizeObserver(() => requestEvaluation())
    : null;

  function registerVideo(video) {
    if (!(video instanceof HTMLVideoElement) || videos.has(video)) return false;
    videos.add(video);
    playback.set(video, {
      lastTime: Number.isFinite(video.currentTime) ? video.currentTime : 0,
      lastAdvancedAt: 0,
      lastPlayedAt: 0,
      lastInteractionAt: 0,
      awaitingData: false,
    });
    return true;
  }

  function registerVideosBelow(node) {
    if (!(node instanceof Element)) return false;
    let addedVideo = node instanceof HTMLVideoElement && registerVideo(node);
    node.querySelectorAll?.("video").forEach((video) => {
      if (registerVideo(video)) addedVideo = true;
    });
    return addedVideo;
  }

  function unregisterVideosBelow(node) {
    if (!(node instanceof Element)) return false;
    let removedActiveVideo = false;
    if (node instanceof HTMLVideoElement) {
      removedActiveVideo = node === activeVideo;
      videos.delete(node);
    }
    node.querySelectorAll?.("video").forEach((video) => {
      if (video === activeVideo) removedActiveVideo = true;
      videos.delete(video);
    });
    return removedActiveVideo;
  }

  function stateFor(video) {
    registerVideo(video);
    return playback.get(video);
  }

  function noteVideoEvent(event) {
    if (!(event.target instanceof HTMLVideoElement)) return;
    const state = stateFor(event.target);
    if (event.type === "emptied" || event.type === "loadstart") {
      state.awaitingData = true;
      if (event.target === activeVideo) activeVideoTarget = null;
    } else if (event.type === "loadeddata" || event.type === "playing") {
      state.awaitingData = false;
    }
    const now = performance.now();
    if (event.type === "play" || event.type === "playing") state.lastPlayedAt = now;
    if (event.isTrusted) state.lastInteractionAt = now;
    requestEvaluation(event.type !== "timeupdate");
  }

  function ensureOverlay() {
    if (overlayHost?.isConnected) {
      mountOverlayForFullscreen();
      return;
    }

    overlayHost = document.createElement("div");
    overlayHost.id = "downbender-active-video-control";
    Object.assign(overlayHost.style, {
      position: "fixed",
      inset: "0 auto auto 0",
      zIndex: "2147483647",
      display: "none",
      pointerEvents: "none",
      transform: "translate3d(0, 0, 0)",
    });

    const shadow = overlayHost.attachShadow({ mode: "closed" });
    const style = document.createElement("style");
    style.textContent = `
      :host {
        --db-canvas: #080808;
        --db-surface: #111111;
        --db-raised: #171717;
        --db-border: #292929;
        --db-border-strong: #454545;
        --db-text: #f4f4f4;
        --db-muted: #898989;
        --db-accent: #66d9ff;
        --db-success: #67d391;
        --db-warning: #f1ba62;
        --db-danger: #ff6b6b;
        color-scheme: dark;
      }
      .control {
        display: inline-flex;
        position: relative;
        pointer-events: auto;
      }
      .download {
        appearance: none;
        box-sizing: border-box;
        display: inline-flex;
        align-items: center;
        gap: 6px;
        height: 32px;
        margin: 0;
        padding: 4px 10px 4px 4px;
        overflow: hidden;
        isolation: isolate;
        position: relative;
        border: 1px solid var(--db-border-strong);
        border-radius: 6px;
        background: var(--db-surface);
        color: var(--db-text);
        cursor: pointer;
        font: 600 11px/1 ui-monospace, "SFMono-Regular", Menlo, Monaco, Consolas, "Liberation Mono", monospace;
        letter-spacing: .04em;
        pointer-events: auto;
        text-transform: uppercase;
        white-space: nowrap;
        transition: background-color 100ms ease, border-color 100ms ease, color 100ms ease;
      }
      .download:hover {
        border-color: var(--db-accent);
        background: var(--db-raised);
      }
      .download:active {
        background: var(--db-accent);
        color: var(--db-canvas);
      }
      .download:focus-visible,
      .dismiss:focus-visible {
        outline: 2px solid var(--db-accent);
        outline-offset: 2px;
      }
      .mark {
        display: grid;
        flex: 0 0 auto;
        width: 22px;
        height: 22px;
        place-items: center;
        border-radius: 5px;
      }
      .mark img {
        display: block;
        width: 22px;
        height: 22px;
        object-fit: contain;
      }
      .download[data-state="sending"] .mark img {
        animation: db-status-pulse 650ms steps(2, end) infinite alternate;
      }
      .download[data-state="sending"] {
        border-color: var(--db-warning);
        color: var(--db-warning);
      }
      .download[data-state="sent"] {
        border-color: var(--db-success);
        color: var(--db-success);
      }
      .download[data-state="error"] {
        border-color: var(--db-danger);
        color: var(--db-danger);
      }
      .download[data-state="sending"]:active {
        background: var(--db-warning);
        color: var(--db-canvas);
      }
      .download[data-state="sent"]:active {
        background: var(--db-success);
        color: var(--db-canvas);
      }
      .download[data-state="error"]:active {
        background: var(--db-danger);
        color: var(--db-canvas);
      }
      .dismiss {
        appearance: none;
        box-sizing: border-box;
        display: grid;
        position: absolute;
        top: -9px;
        right: -9px;
        width: 22px;
        height: 22px;
        margin: 0;
        padding: 0 0 1px;
        place-items: center;
        border: 1px solid var(--db-border-strong);
        border-radius: 5px;
        background: var(--db-canvas);
        color: var(--db-muted);
        cursor: pointer;
        font: 700 12px/1 ui-monospace, "SFMono-Regular", Menlo, Monaco, Consolas, "Liberation Mono", monospace;
        pointer-events: auto;
        transition: background-color 100ms ease, border-color 100ms ease, color 100ms ease;
      }
      .dismiss:hover {
        border-color: var(--db-danger);
        background: var(--db-raised);
        color: var(--db-danger);
      }
      .dismiss:active {
        background: var(--db-danger);
        color: var(--db-canvas);
      }
      @keyframes db-status-pulse {
        to { opacity: .55; }
      }
      @media (prefers-reduced-motion: reduce) {
        .download, .dismiss { transition: none; }
        .download[data-state="sending"] .mark img { animation: none; }
      }
    `;

    const control = document.createElement("div");
    control.className = "control";
    overlayButton = document.createElement("button");
    overlayButton.className = "download";
    overlayButton.type = "button";
    overlayButton.title = "Download this video with Downbender";
    overlayButton.setAttribute("aria-label", "Download this video with Downbender");
    const mark = document.createElement("span");
    mark.className = "mark";
    const appIcon = document.createElement("img");
    appIcon.src = extensionAPI.runtime.getURL("icons/icon-128.png");
    appIcon.alt = "";
    mark.append(appIcon);
    overlayText = document.createElement("span");
    overlayText.textContent = "Download";
    overlayButton.append(mark, overlayText);
    const dismissButton = document.createElement("button");
    dismissButton.className = "dismiss";
    dismissButton.type = "button";
    dismissButton.textContent = "×";
    dismissButton.title = "Hide for this video until the page reloads";
    dismissButton.setAttribute("aria-label", "Hide for this video until the page reloads");
    control.append(overlayButton, dismissButton);
    shadow.append(style, control);
    document.documentElement.append(overlayHost);

    control.addEventListener("pointerenter", () => { overlayHovered = true; });
    control.addEventListener("pointerleave", () => {
      overlayHovered = false;
      requestEvaluation(true);
    });
    overlayButton.addEventListener("click", sendActiveVideo);
    dismissButton.addEventListener("click", dismissActiveVideo);
  }

  function mountOverlayForFullscreen() {
    if (!overlayHost) return;
    const fullscreen = document.fullscreenElement;
    // YouTube and most custom players fullscreen a container, where an extension control can
    // remain visible. A raw <video> is a replaced element and cannot render injected children.
    const parent = fullscreen && !(fullscreen instanceof HTMLVideoElement)
      ? fullscreen
      : document.documentElement;
    if (overlayHost.parentElement !== parent) parent.append(overlayHost);
  }

  function isPointerInside(rect) {
    return pointerX >= rect.left && pointerX <= rect.right &&
      pointerY >= rect.top && pointerY <= rect.bottom;
  }

  function visibleArea(rect) {
    const width = Math.max(0, Math.min(rect.right, innerWidth) - Math.max(rect.left, 0));
    const height = Math.max(0, Math.min(rect.bottom, innerHeight) - Math.max(rect.top, 0));
    return width * height;
  }

  function isEligible(video, rect) {
    if (!video.isConnected || rect.width < MIN_WIDTH || rect.height < MIN_HEIGHT) return false;
    // Live WebRTC feeds are calls, camera previews, or screen shares—not downloadable videos.
    if (typeof MediaStream !== "undefined" && video.srcObject instanceof MediaStream) return false;
    if (visibleArea(rect) < MIN_WIDTH * MIN_HEIGHT * 0.35) return false;
    const style = getComputedStyle(video);
    if (style.display === "none" || style.visibility === "hidden" || Number(style.opacity) < 0.05) return false;
    if (location.hostname.endsWith("youtube.com") && video.closest(".html5-video-player.ad-showing")) return false;
    return true;
  }

  function scoreVideo(video, rect, state, now) {
    const time = Number.isFinite(video.currentTime) ? video.currentTime : 0;
    if (Math.abs(time - state.lastTime) >= 0.025) state.lastAdvancedAt = now;
    state.lastTime = time;

    const playing = !video.paused && !video.ended && video.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA;
    const hoveredPreview = isPointerInside(rect) && now - state.lastAdvancedAt < ACTIVE_GRACE_MS;
    if (!playing && !hoveredPreview && !(overlayHovered && video === activeVideo)) return null;
    if (isDismissed(video)) return null;

    let score = playing ? 10_000 : 4_000;
    if (isPointerInside(rect)) score += 3_000;
    if (!video.muted && video.volume > 0) score += 500;
    score += Math.min(2_000, visibleArea(rect) / 500);
    score += Math.max(0, 500 - (now - state.lastPlayedAt) / 10);
    score += Math.max(0, 300 - (now - state.lastInteractionAt) / 10);
    return score;
  }

  function positionOverlay(video) {
    ensureOverlay();
    const rect = video.getBoundingClientRect();
    const width = overlayButton.offsetWidth || 104;
    const height = overlayButton.offsetHeight || 30;
    const left = Math.max(8, Math.min(innerWidth - width - 8, rect.right - width - 10));
    const top = Math.max(8, Math.min(innerHeight - height - 8, rect.top + 10));
    overlayHost.style.transform = `translate3d(${Math.round(left)}px, ${Math.round(top)}px, 0)`;
  }

  function observeActiveVideoSize(video) {
    if (resizeObservedVideo === video) return;
    if (resizeObservedVideo) activeVideoResizeObserver?.unobserve(resizeObservedVideo);
    resizeObservedVideo = video;
    if (resizeObservedVideo) activeVideoResizeObserver?.observe(resizeObservedVideo);
  }

  function setActiveVideo(video) {
    if (!video) {
      if (!overlayHovered && overlayHost) overlayHost.style.display = "none";
      activeVideo = overlayHovered ? activeVideo : null;
      if (!activeVideo) activeVideoTarget = null;
      observeActiveVideoSize(activeVideo);
      return;
    }
    if (video !== activeVideo || !matchesActiveVideoTarget(video)) activeVideoTarget = null;
    const target = targetFor(video);
    if (target) {
      // YouTube clears the preview's href and rectangle when the pointer enters our
      // control. Resolve while the preview is visible, before that teardown happens.
      activeVideoTarget = {
        video,
        url: target,
        mediaURL: video.currentSrc || video.src,
        pageURL: location.href,
      };
    }
    activeVideo = video;
    observeActiveVideoSize(video);
    ensureOverlay();
    overlayHost.style.display = "block";
    positionOverlay(video);
  }

  function evaluate() {
    if (document.hidden) return;
    const now = performance.now();
    lastEvaluation = now;
    clearTimeout(graceExpiryTimer);
    graceExpiryTimer = null;

    let winner = null;
    let winningScore = -Infinity;
    for (const video of videos) {
      if (!video.isConnected) {
        videos.delete(video);
        continue;
      }
      const rect = video.getBoundingClientRect();
      if (!isEligible(video, rect)) continue;
      const score = scoreVideo(video, rect, stateFor(video), now);
      if (score !== null && score > winningScore) {
        winner = video;
        winningScore = score;
      }
    }
    setActiveVideo(winner);

    // A paused hover-preview is eligible only for ACTIVE_GRACE_MS. Schedule its one
    // expiry evaluation explicitly so removing the old interval cannot leave the
    // overlay visible indefinitely on an otherwise idle page.
    if (winner && (winner.paused || winner.ended)) {
      const winnerState = stateFor(winner);
      const remainingGrace = ACTIVE_GRACE_MS - (now - winnerState.lastAdvancedAt);
      if (remainingGrace > 0) {
        graceExpiryTimer = setTimeout(() => {
          graceExpiryTimer = null;
          requestEvaluation(true);
        }, remainingGrace + 1);
      }
    }
  }

  // Coalesce event bursts and guarantee one trailing evaluation. Event-driven detection
  // avoids waking every matching frame forever when the page is idle.
  function requestEvaluation(immediate = false) {
    if (document.hidden) return;
    const elapsed = performance.now() - lastEvaluation;
    if (immediate || elapsed >= EVALUATION_THROTTLE_MS) {
      clearTimeout(evaluationTimer);
      evaluationTimer = null;
      evaluate();
      return;
    }
    if (evaluationTimer !== null) return;
    evaluationTimer = setTimeout(() => {
      evaluationTimer = null;
      evaluate();
    }, EVALUATION_THROTTLE_MS - elapsed);
  }

  function noteActiveVideoLayoutEvent(event) {
    if (!activeVideo) return;
    if (
      event.target === activeVideo
      || event.target.contains?.(activeVideo)
      || activeVideo.contains(event.target)
    ) {
      requestEvaluation();
    }
  }

  function youtubeURLFromCard(card) {
    const links = card?.querySelectorAll?.(YOUTUBE_LINK_SELECTOR) || [];
    for (const link of links) {
      const target = singleVideoDownloadURL(link.href);
      if (target) return target;
    }
    return null;
  }

  function youtubeURLFromElement(element) {
    if (!(element instanceof Element)) return null;

    const directLink = element.closest("a[href]");
    const directTarget = directLink ? singleVideoDownloadURL(directLink.href) : null;
    if (directTarget) return directTarget;

    const card = element.closest(YOUTUBE_CARD_SELECTOR);
    return youtubeURLFromCard(card);
  }

  function overlapArea(first, second) {
    const width = Math.max(0, Math.min(first.right, second.right) - Math.max(first.left, second.left));
    const height = Math.max(0, Math.min(first.bottom, second.bottom) - Math.max(first.top, second.top));
    return width * height;
  }

  function youtubeURLAtPoint(x, y) {
    if (x < 0 || y < 0 || x > innerWidth || y > innerHeight) return null;
    for (const element of document.elementsFromPoint(x, y)) {
      const target = youtubeURLFromElement(element);
      if (target) return target;
    }
    return null;
  }

  function youtubeURLOverlappingVideo(video) {
    const videoRect = video.getBoundingClientRect();
    const minimumOverlap = Math.max(400, videoRect.width * videoRect.height * 0.08);
    let bestTarget = null;
    let bestOverlap = 0;

    // YouTube sometimes portals the preview player outside its card in the DOM. Match the
    // preview back to the underlying card by screen position instead of DOM ancestry.
    for (const card of document.querySelectorAll(YOUTUBE_CARD_SELECTOR)) {
      const overlap = overlapArea(videoRect, card.getBoundingClientRect());
      if (overlap <= bestOverlap || overlap < minimumOverlap) continue;
      const target = youtubeURLFromCard(card);
      if (!target) continue;
      bestTarget = target;
      bestOverlap = overlap;
    }
    if (bestTarget) return bestTarget;

    // New YouTube layouts may omit a stable card element, but their thumbnail link still
    // occupies the same rectangle as the preview.
    for (const link of document.querySelectorAll(YOUTUBE_LINK_SELECTOR)) {
      const overlap = overlapArea(videoRect, link.getBoundingClientRect());
      if (overlap <= bestOverlap || overlap < minimumOverlap) continue;
      const target = singleVideoDownloadURL(link.href);
      if (!target) continue;
      bestTarget = target;
      bestOverlap = overlap;
    }
    return bestTarget;
  }

  function youtubeCardURL(video) {
    if (!IS_YOUTUBE_DOCUMENT) return null;
    const pageTarget = singleVideoDownloadURL(location.href);
    if (pageTarget) return pageTarget;

    const nestedTarget = youtubeURLFromElement(video);
    if (nestedTarget) return nestedTarget;

    const videoRect = video.getBoundingClientRect();
    if (lastPointedYouTubeVideo &&
        performance.now() - lastPointedYouTubeVideo.at < 10_000 &&
        lastPointedYouTubeVideo.x >= videoRect.left && lastPointedYouTubeVideo.x <= videoRect.right &&
        lastPointedYouTubeVideo.y >= videoRect.top && lastPointedYouTubeVideo.y <= videoRect.bottom) {
      return lastPointedYouTubeVideo.url;
    }

    const centerTarget = youtubeURLAtPoint(
      videoRect.left + videoRect.width / 2,
      videoRect.top + videoRect.height / 2,
    );
    return centerTarget || youtubeURLOverlappingVideo(video);
  }

  function targetFor(video) {
    // A reused preview can retain its previous href during a new media load.
    if (IS_YOUTUBE_DOCUMENT && stateFor(video).awaitingData) return null;
    const youtube = youtubeCardURL(video);
    if (youtube) return youtube;
    // On a YouTube listing page, falling back to the page URL can enqueue a Mix or playlist.
    // The overlay must fail closed unless its exact video ID was found in the surrounding card.
    if (IS_YOUTUBE_DOCUMENT) return null;

    const enclosingLink = video.closest("a[href]");
    if (enclosingLink?.href && /^https?:/i.test(enclosingLink.href)) {
      return canonicalDownloadURL(enclosingLink.href);
    }

    const canonical = document.querySelector("link[rel='canonical'][href]")?.href;
    if (canonical && /^https?:/i.test(canonical)) return canonicalDownloadURL(canonical);
    return canonicalDownloadURL(location.href);
  }

  function matchesActiveVideoTarget(video) {
    return activeVideoTarget?.video === video
      && activeVideoTarget.mediaURL === (video.currentSrc || video.src)
      && activeVideoTarget.pageURL === location.href;
  }

  function activeTargetFor(video) {
    return targetFor(video) || (matchesActiveVideoTarget(video) ? activeVideoTarget.url : null);
  }

  function dismissalKeyFor(video) {
    const youtube = IS_YOUTUBE_DOCUMENT ? activeTargetFor(video) : null;
    if (youtube) return `youtube:${youtube}`;

    const enclosingLink = video.closest("a[href]");
    if (enclosingLink?.href && /^https?:/i.test(enclosingLink.href)) {
      return `link:${canonicalDownloadURL(enclosingLink.href)}`;
    }

    const mediaURL = video.currentSrc || video.src;
    if (/^https?:/i.test(mediaURL)) return `media:${mediaURL}`;
    return null;
  }

  function isDismissed(video) {
    if (dismissedVideos.has(video)) return true;
    if (dismissedTargets.size === 0) return false;
    const key = dismissalKeyFor(video);
    return Boolean(key && dismissedTargets.has(key));
  }

  function dismissActiveVideo(event) {
    event.preventDefault();
    event.stopPropagation();
    const video = activeVideo;
    if (!video) return;

    const key = dismissalKeyFor(video);
    if (key) dismissedTargets.add(key);
    else dismissedVideos.add(video);

    clearTimeout(feedbackTimer);
    feedbackTimer = null;
    overlayButton.dataset.state = "";
    overlayText.textContent = "Download";
    overlayButton.title = "Download this video with Downbender";
    overlayButton.setAttribute("aria-label", "Download this video with Downbender");
    overlayHovered = false;
    activeVideo = null;
    activeVideoTarget = null;
    overlayHost.style.display = "none";
    requestEvaluation(true);
  }

  function setFeedback(state, text, title) {
    ensureOverlay();
    clearTimeout(feedbackTimer);
    overlayButton.dataset.state = state;
    overlayText.textContent = text;
    overlayButton.title = title;
    overlayButton.setAttribute("aria-label", title);
    if (activeVideo) {
      requestAnimationFrame(() => {
        if (activeVideo) positionOverlay(activeVideo);
      });
    }
    if (state === "sending") {
      feedbackTimer = null;
      return;
    }
    feedbackTimer = setTimeout(() => {
      overlayButton.dataset.state = "";
      overlayText.textContent = "Download";
      overlayButton.title = "Download this video with Downbender";
      overlayButton.setAttribute("aria-label", "Download this video with Downbender");
      if (activeVideo) positionOverlay(activeVideo);
    }, state === "error" ? 2600 : 1400);
  }

  async function sendActiveVideo(event) {
    event.preventDefault();
    event.stopPropagation();
    const video = activeVideo;
    if (!video) return;
    const target = activeTargetFor(video);
    if (!target) {
      setFeedback("error", "Video not found", "Could not identify this single video");
      return;
    }
    setFeedback("sending", "Sending…", "Sending this video to Downbender");
    try {
      const response = await extensionAPI.runtime.sendMessage({
        type: "downbender-enqueue",
        url: target,
        source: "active-video-overlay",
        title: document.title,
        pageURL: location.href,
        mediaURL: /^https?:/i.test(video.currentSrc || "") ? video.currentSrc : null,
      });
      if (!response?.ok) throw new Error(response?.message || "Could not reach Downbender.");
      if (response.review === true) {
        setFeedback("sent", "Review in app", "Choose the format in Downbender to start the download");
      } else if (response.confirmed === false) {
        setFeedback("sent", "Sent", "Link sent to Downbender");
      } else {
        setFeedback("sent", "Added", "Video added to Downbender");
      }
    } catch (error) {
      const message = error instanceof Error ? error.message : "Could not reach Downbender.";
      setFeedback("error", "Not confirmed", message);
    }
  }

  function updatePointedYouTubeVideo() {
    youtubePointerTimer = null;
    if (!IS_YOUTUBE_DOCUMENT || document.hidden) return;
    lastYouTubePointerLookup = performance.now();
    const pointedURL = youtubeURLAtPoint(pointerX, pointerY);
    if (pointedURL) {
      lastPointedYouTubeVideo = {
        url: pointedURL,
        x: pointerX,
        y: pointerY,
        at: lastYouTubePointerLookup,
      };
    }
    requestEvaluation();
  }

  function requestYouTubePointerLookup() {
    if (!IS_YOUTUBE_DOCUMENT || document.hidden) return;
    const elapsed = performance.now() - lastYouTubePointerLookup;
    if (elapsed >= YOUTUBE_POINTER_THROTTLE_MS) {
      clearTimeout(youtubePointerTimer);
      updatePointedYouTubeVideo();
      return;
    }
    if (youtubePointerTimer !== null) return;
    youtubePointerTimer = setTimeout(
      updatePointedYouTubeVideo,
      YOUTUBE_POINTER_THROTTLE_MS - elapsed,
    );
  }

  document.querySelectorAll("video").forEach(registerVideo);
  new MutationObserver((records) => {
    let addedVideo = false;
    let removedActiveVideo = false;
    let activeLayoutChanged = false;
    for (const record of records) {
      if (record.type === "childList") {
        record.addedNodes.forEach((node) => {
          if (registerVideosBelow(node)) addedVideo = true;
        });
        record.removedNodes.forEach((node) => {
          if (unregisterVideosBelow(node)) removedActiveVideo = true;
        });
      }
      if (activeVideo && (
        record.target === activeVideo
        || record.target.contains?.(activeVideo)
        || activeVideo.contains(record.target)
      )) {
        activeLayoutChanged = true;
      }
    }
    if (
      addedVideo
      || removedActiveVideo
      || activeLayoutChanged
      || (activeVideo && !activeVideo.isConnected)
    ) {
      requestEvaluation();
    }
  }).observe(document.documentElement, {
    attributes: true,
    attributeFilter: ["class", "style", "hidden"],
    childList: true,
    subtree: true,
  });

  for (const name of ["play", "playing", "pause", "ended", "loadeddata", "timeupdate", "emptied", "loadstart"]) {
    document.addEventListener(name, noteVideoEvent, true);
  }
  document.addEventListener("pointermove", (event) => {
    pointerX = event.clientX;
    pointerY = event.clientY;
    requestYouTubePointerLookup();
    requestEvaluation();
  }, { capture: true, passive: true });
  document.addEventListener("pointerdown", (event) => {
    if (event.target instanceof HTMLVideoElement) stateFor(event.target).lastInteractionAt = performance.now();
  }, true);
  addEventListener("scroll", () => requestEvaluation(), { capture: true, passive: true });
  addEventListener("resize", () => requestEvaluation(), { passive: true });
  addEventListener("popstate", () => requestEvaluation(true));
  addEventListener("hashchange", () => requestEvaluation(true));
  document.addEventListener("yt-navigate-finish", () => requestEvaluation(true));
  document.addEventListener("transitionend", noteActiveVideoLayoutEvent, true);
  document.addEventListener("animationend", noteActiveVideoLayoutEvent, true);
  document.addEventListener("fullscreenchange", () => requestEvaluation(true));
  document.addEventListener("visibilitychange", () => {
    if (document.hidden) {
      clearTimeout(evaluationTimer);
      clearTimeout(graceExpiryTimer);
      clearTimeout(youtubePointerTimer);
      evaluationTimer = null;
      graceExpiryTimer = null;
      youtubePointerTimer = null;
      overlayHovered = false;
      activeVideo = null;
      activeVideoTarget = null;
      if (overlayHost) overlayHost.style.display = "none";
    } else {
      requestEvaluation(true);
    }
  });
  requestEvaluation(true);
})();
