(() => {
    'use strict';

    const STORAGE_KEY = 'howtocookviewer.floatingAssistant.v1';

    function resolveSameOriginUrl(rawUrl) {
        if (!rawUrl || typeof rawUrl !== 'string') return null;
        try {
            const parsed = new URL(rawUrl, window.location.origin);
            if (parsed.origin !== window.location.origin) return null;
            if (!['http:', 'https:'].includes(parsed.protocol)) return null;
            return parsed.href;
        } catch {
            return null;
        }
    }

    function filterCuratedEvents(events) {
        return (events || []).filter(event =>
            event &&
            event.IsMeta !== true &&
            ['ToolCall', 'ToolExecution'].includes(event.Kind) &&
            ['Proposed', 'Started', 'Succeeded', 'Failed', 'Deferred'].includes(event.Status)
        ).slice(0, 20);
    }

    function sanitizeRenderedAssistantHtml(fragment) {
        for (const img of Array.from(fragment.querySelectorAll('img'))) {
            img.removeAttribute('srcset');
            img.removeAttribute('sizes');
            img.removeAttribute('ping');
            const safeSrc = resolveSameOriginUrl(img.getAttribute('src'));
            if (!safeSrc) {
                img.remove();
            } else {
                img.setAttribute('src', safeSrc);
                img.setAttribute('referrerpolicy', 'no-referrer');
                img.setAttribute('loading', 'lazy');
            }
        }

        for (const source of Array.from(fragment.querySelectorAll('source'))) {
            source.removeAttribute('srcset');
            const safeSrc = resolveSameOriginUrl(source.getAttribute('src'));
            if (!safeSrc) {
                source.remove();
            } else {
                source.setAttribute('src', safeSrc);
            }
        }

        for (const anchor of Array.from(fragment.querySelectorAll('a'))) {
            const rawHref = anchor.getAttribute('href');
            if (!rawHref) continue;
            try {
                const parsed = new URL(rawHref, window.location.origin);
                if (!['http:', 'https:'].includes(parsed.protocol)) {
                    anchor.removeAttribute('href');
                    anchor.removeAttribute('target');
                    anchor.removeAttribute('rel');
                    continue;
                }
                if (parsed.origin !== window.location.origin) {
                    anchor.setAttribute('href', parsed.href);
                    anchor.setAttribute('target', '_blank');
                    anchor.setAttribute('rel', 'noopener noreferrer nofollow');
                }
            } catch {
                anchor.removeAttribute('href');
                anchor.removeAttribute('target');
                anchor.removeAttribute('rel');
            }
        }
    }

    function renderMarkdownSafe(target, markdownText) {
        try {
            const renderFn = window.AiursoftMarkdownUi?.renderMarkdown;
            if (typeof renderFn !== 'function') throw new Error('Markdown renderer unavailable');
            const template = document.createElement('template');
            template.innerHTML = renderFn(markdownText || '');
            sanitizeRenderedAssistantHtml(template.content);
            target.style.whiteSpace = '';
            target.replaceChildren(template.content);
        } catch {
            target.style.whiteSpace = 'pre-wrap';
            target.textContent = markdownText || '';
        }
    }

    function upgradeInlineCitations(container, citations) {
        const verified = new Map();
        for (const citation of citations || []) {
            const href = resolveSameOriginUrl(citation?.Url);
            if (citation?.Label && href) {
                verified.set(citation.Label, {
                    href,
                    title: citation.Title || citation.Label,
                    shortLabel: citation.Label.replace(/^\[|\]$/g, '')
                });
            }
        }
        if (verified.size === 0) return;

        const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT, {
            acceptNode(node) {
                const parent = node.parentElement;
                if (!parent) return NodeFilter.FILTER_REJECT;
                if (parent.closest('pre, code, a')) return NodeFilter.FILTER_REJECT;
                return /\[R\d+\]/.test(node.nodeValue || '')
                    ? NodeFilter.FILTER_ACCEPT
                    : NodeFilter.FILTER_SKIP;
            }
        });

        const textNodes = [];
        let current;
        while ((current = walker.nextNode())) {
            textNodes.push(current);
        }

        const tokenPattern = /(\[R\d+\])/g;
        for (const textNode of textNodes) {
            const parts = (textNode.nodeValue || '').split(tokenPattern);
            if (parts.length <= 1) continue;
            const fragment = document.createDocumentFragment();
            let replaced = false;
            for (const part of parts) {
                const entry = verified.get(part);
                if (entry) {
                    const badge = document.createElement('a');
                    badge.className = 'doc-inline-citation';
                    badge.href = entry.href;
                    badge.setAttribute('aria-label', entry.title);
                    badge.dataset.citationBadge = entry.shortLabel;
                    badge.dataset.citationTitle = entry.title;
                    try {
                        const parsed = new URL(entry.href);
                        badge.dataset.citationPath = parsed.searchParams.get('path') || decodeURIComponent(parsed.pathname);
                    } catch {
                        badge.dataset.citationPath = '';
                    }
                    badge.textContent = entry.shortLabel;
                    fragment.append(badge);
                    replaced = true;
                } else if (part) {
                    fragment.append(document.createTextNode(part));
                }
            }
            if (replaced && textNode.parentNode) {
                textNode.parentNode.replaceChild(fragment, textNode);
            }
        }
    }

    /* ======================================================================
       1. Floating Bottom-Right Reading Assistant (#doc-assistant-widget)
       ====================================================================== */
    function initFloatingWidget(root) {
        const panel = document.getElementById('doc-assistant-panel');
        const backdrop = document.getElementById('doc-assistant-backdrop');
        const toggleBtn = document.getElementById('doc-assistant-toggle');
        const minimizeBtn = document.getElementById('doc-assistant-minimize');
        const resetBtn = document.getElementById('doc-assistant-new');
        const historyBtn = document.getElementById('doc-assistant-history-btn');
        const historyBadge = document.getElementById('doc-assistant-history-badge');
        const historyPopover = document.getElementById('doc-assistant-history-popover');
        const historyListEl = document.getElementById('doc-assistant-history-list');
        const historyEmptyEl = document.getElementById('doc-assistant-history-empty');
        const viewport = document.getElementById('doc-assistant-viewport');
        const welcome = document.getElementById('doc-assistant-welcome');
        const messagesEl = document.getElementById('doc-assistant-chat');
        const liveEl = document.getElementById('doc-assistant-live');
        const statusEl = document.getElementById('doc-assistant-status');
        const form = document.getElementById('doc-assistant-form');
        const input = document.getElementById('doc-assistant-input');
        const sendBtn = document.getElementById('doc-assistant-send');
        const stopBtn = document.getElementById('doc-assistant-cancel');

        if (!panel || !toggleBtn || !form || !input || !sendBtn || !stopBtn || !messagesEl || !liveEl || !viewport) {
            return;
        }

        const tokenInput = form.querySelector('input[name="__RequestVerificationToken"]');
        const csrfToken = tokenInput ? tokenInput.value : '';
        const headers = { 'Content-Type': 'application/json', RequestVerificationToken: csrfToken };
        const currentDocPath = (root.dataset.currentDocPath || '').trim();
        const hasCurrentDoc = currentDocPath.length > 0;

        let conversationId = null;
        let isOpen = false;
        let isExpanded = false;
        let historyOpen = false;
        let recentConversations = [];
        let busy = false;
        let isCancelling = false;
        let generation = 0;
        let version = -1;
        let timer = null;
        let delay = 550;
        let lastSubmittedPrompt = '';

        function loadSavedState() {
            try {
                const raw = window.sessionStorage.getItem(STORAGE_KEY);
                if (!raw) return { conversationId: null, isOpen: false, isExpanded: false };
                const parsed = JSON.parse(raw);
                return {
                    conversationId: typeof parsed?.conversationId === 'string' && parsed.conversationId.length > 0
                        ? parsed.conversationId
                        : null,
                    isOpen: parsed?.isOpen === true,
                    isExpanded: parsed?.isExpanded === true
                };
            } catch {
                return { conversationId: null, isOpen: false, isExpanded: false };
            }
        }

        function saveState() {
            try {
                window.sessionStorage.setItem(STORAGE_KEY, JSON.stringify({
                    conversationId,
                    isOpen,
                    isExpanded
                }));
            } catch {
                // Ignore storage quota / privacy mode errors.
            }
        }

        function autoResizeTextarea() {
            if (!input.value) {
                input.style.height = '';
                input.style.overflowY = 'hidden';
            } else {
                input.style.height = 'auto';
                const nextHeight = Math.min(input.scrollHeight, 108);
                input.style.height = `${nextHeight}px`;
                input.style.overflowY = input.scrollHeight > 108 ? 'auto' : 'hidden';
            }
            updateSendDisabled();
        }

        function updateSendDisabled() {
            sendBtn.disabled = busy || input.value.trim().length === 0;
        }

        function updateHistoryBadge() {
            if (!historyBadge) return;
            const count = recentConversations.length;
            const shouldShow = count > 1 || (count === 1 && !conversationId);
            historyBadge.hidden = !shouldShow;
            historyBadge.textContent = shouldShow ? String(count) : '';
        }

        function createTrashIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M4.5 4.5L11.5 11.5M11.5 4.5L4.5 11.5');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.6');
            path.setAttribute('stroke-linecap', 'round');
            svg.append(path);
            return svg;
        }

        function renderHistoryList() {
            if (!historyListEl || !historyEmptyEl) return;
            historyListEl.replaceChildren();
            updateHistoryBadge();

            if (recentConversations.length === 0) {
                historyEmptyEl.hidden = false;
                historyListEl.hidden = true;
                return;
            }

            historyEmptyEl.hidden = true;
            historyListEl.hidden = false;

            for (const item of recentConversations) {
                const itemId = String(item.ConversationId || '');
                if (!itemId) continue;

                const isCurrent = conversationId && itemId.toLowerCase() === conversationId.toLowerCase();
                const row = document.createElement('div');
                row.className = `doc-assistant-history-item${isCurrent ? ' is-current' : ''}`;
                row.dataset.conversationId = itemId;

                const selectBtn = document.createElement('button');
                selectBtn.type = 'button';
                selectBtn.className = 'doc-assistant-history-select';

                const titleEl = document.createElement('div');
                titleEl.className = 'doc-assistant-history-title';
                titleEl.textContent = item.Title || 'Conversation';

                const metaEl = document.createElement('div');
                metaEl.className = 'doc-assistant-history-meta';

                if (isCurrent) {
                    const currentPill = document.createElement('span');
                    currentPill.className = 'doc-assistant-history-pill';
                    currentPill.textContent = form.dataset.historyCurrent || 'Current';
                    metaEl.append(currentPill);
                } else if (item.Active) {
                    const activePill = document.createElement('span');
                    activePill.className = 'doc-assistant-history-pill';
                    activePill.textContent = form.dataset.historyThinking || 'Generating…';
                    metaEl.append(activePill);
                }

                const turnsSpan = document.createElement('span');
                const turnsCount = Math.max(1, Number(item.TurnCount) || 1);
                turnsSpan.textContent = `${turnsCount} ${form.dataset.turnsLabel || 'turns'}`;
                metaEl.append(turnsSpan);

                selectBtn.append(titleEl, metaEl);
                selectBtn.addEventListener('click', () => {
                    void switchToConversation(itemId);
                });

                const deleteBtn = document.createElement('button');
                deleteBtn.type = 'button';
                deleteBtn.className = 'doc-assistant-history-delete';
                deleteBtn.title = form.dataset.historyDelete || 'Remove conversation';
                deleteBtn.setAttribute('aria-label', form.dataset.historyDelete || 'Remove conversation');
                deleteBtn.append(createTrashIconSvg());
                deleteBtn.addEventListener('click', event => {
                    event.stopPropagation();
                    void deleteConversation(itemId);
                });

                row.append(selectBtn, deleteBtn);
                historyListEl.append(row);
            }
        }

        async function refreshConversations() {
            if (!form.dataset.conversations) return;
            try {
                const response = await window.fetch(form.dataset.conversations, { cache: 'no-store' });
                if (!response.ok || response.redirected) return;
                const payload = await response.json();
                recentConversations = Array.isArray(payload?.Conversations) ? payload.Conversations : [];
                renderHistoryList();
            } catch {
                // Non-critical UI refresh; ignore transient errors.
            }
        }

        function setHistoryOpen(nextOpen) {
            if (!historyPopover || !historyBtn) return;
            historyOpen = Boolean(nextOpen);
            historyPopover.hidden = !historyOpen;
            historyBtn.classList.toggle('is-active', historyOpen);
            historyBtn.setAttribute('aria-expanded', historyOpen ? 'true' : 'false');
            if (historyOpen) {
                renderHistoryList();
                void refreshConversations();
            }
        }

        async function switchToConversation(targetId) {
            setHistoryOpen(false);
            if (!targetId) return;
            if (conversationId && targetId.toLowerCase() === conversationId.toLowerCase() && messagesEl.children.length > 0) {
                input.focus();
                return;
            }

            const currentGeneration = ++generation;
            closeStream();
            clearStreamingBubble();
            window.clearTimeout(timer);
            conversationId = targetId;
            version = -1;
            saveState();
            messagesEl.replaceChildren();
            setStatusBanner('');
            setBusy(false);
            renderHistoryList();
            await poll(currentGeneration, false);
            input.focus();
        }

        async function deleteConversation(targetId) {
            if (!targetId || !form.dataset.delete) return;
            try {
                const response = await window.fetch(
                    `${form.dataset.delete}?conversationId=${encodeURIComponent(targetId)}`,
                    { method: 'POST', headers }
                );
                if (!response.ok || response.redirected) return;

                if (conversationId && targetId.toLowerCase() === conversationId.toLowerCase()) {
                    generation++;
                    closeStream();
                    clearStreamingBubble();
                    window.clearTimeout(timer);
                    conversationId = null;
                    version = -1;
                    saveState();
                    messagesEl.replaceChildren();
                    setStatusBanner('');
                    setBusy(false);
                    syncWelcomeVisibility();
                }

                await refreshConversations();
            } catch {
                // Ignore transient errors.
            }
        }

        function createExpandIconSvg(expanded) {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 20 20');
            svg.setAttribute('width', '16');
            svg.setAttribute('height', '16');
            svg.setAttribute('fill', 'none');
            svg.setAttribute('aria-hidden', 'true');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute(
                'd',
                expanded
                    ? 'M16 4L11.4 8.6M11.2 5.2V8.8H14.8M4 16L8.6 11.4M8.8 14.8V11.2H5.2'
                    : 'M12.5 4H16V7.5M7.5 16H4V12.5M15.8 4.2L11.2 8.8M4.2 15.8L8.8 11.2');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.6');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        const expandBtn = (() => {
            const actionsContainer = historyBtn?.parentElement || resetBtn?.parentElement || minimizeBtn?.parentElement;
            if (!actionsContainer) return null;
            const existing = document.getElementById('doc-assistant-expand');
            if (existing) return existing;
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.id = 'doc-assistant-expand';
            btn.className = 'doc-assistant-icon-btn doc-assistant-expand-btn';
            btn.setAttribute('aria-label', 'Toggle panel width');
            btn.setAttribute('title', 'Toggle panel width');
            btn.setAttribute('aria-pressed', 'false');
            btn.append(createExpandIconSvg(false));
            const anchor = historyBtn || resetBtn || minimizeBtn;
            actionsContainer.insertBefore(btn, anchor);
            return btn;
        })();

        function setExpanded(nextExpanded, options = {}) {
            isExpanded = Boolean(nextExpanded);
            if (options.instant) {
                root.classList.add('no-animate');
            }
            root.classList.toggle('is-expanded', isExpanded);
            if (expandBtn) {
                expandBtn.classList.toggle('is-active', isExpanded);
                expandBtn.setAttribute('aria-pressed', isExpanded ? 'true' : 'false');
                expandBtn.replaceChildren(createExpandIconSvg(isExpanded));
            }
            if (options.instant) {
                window.requestAnimationFrame(() => {
                    window.requestAnimationFrame(() => root.classList.remove('no-animate'));
                });
            }
            if (options.persist !== false) {
                saveState();
            }
        }

        function setOpen(nextOpen, options = {}) {
            isOpen = Boolean(nextOpen);
            if (!isOpen) {
                setHistoryOpen(false);
            }
            if (options.instant) {
                root.classList.add('no-animate');
            }
            root.classList.toggle('is-open', isOpen);
            toggleBtn.setAttribute('aria-expanded', isOpen ? 'true' : 'false');
            panel.setAttribute('aria-hidden', isOpen ? 'false' : 'true');

            if (isOpen) {
                root.classList.remove('has-unread');
                void refreshConversations();
                if (!options.skipFocus && window.matchMedia('(min-width: 768px)').matches) {
                    window.setTimeout(() => input.focus(), options.instant ? 0 : 140);
                }
                scrollToBottom(true);
            }
            if (options.instant) {
                window.requestAnimationFrame(() => {
                    window.requestAnimationFrame(() => root.classList.remove('no-animate'));
                });
            }
            saveState();
        }

        function createRetryIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M13.2 8A5.2 5.2 0 1 1 11.7 4.3M13.2 2.8V5.6H10.4');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.5');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        function createCopyIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const rect = document.createElementNS(ns, 'rect');
            rect.setAttribute('x', '5.2');
            rect.setAttribute('y', '5.2');
            rect.setAttribute('width', '7.6');
            rect.setAttribute('height', '8.2');
            rect.setAttribute('rx', '1.5');
            rect.setAttribute('stroke', 'currentColor');
            rect.setAttribute('stroke-width', '1.4');
            const back = document.createElementNS(ns, 'path');
            back.setAttribute('d', 'M3.2 10.6V3.7C3.2 2.9 3.9 2.2 4.7 2.2H10.6');
            back.setAttribute('stroke', 'currentColor');
            back.setAttribute('stroke-width', '1.4');
            back.setAttribute('stroke-linecap', 'round');
            svg.append(rect, back);
            return svg;
        }

        function createDownArrowIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M8 3.2V12.2M4.3 8.8L8 12.5L11.7 8.8');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.6');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        const scrollBottomBtn = document.createElement('button');
        scrollBottomBtn.type = 'button';
        scrollBottomBtn.className = 'doc-scroll-bottom-btn';
        scrollBottomBtn.hidden = true;
        scrollBottomBtn.setAttribute('aria-label', 'Scroll to bottom');
        scrollBottomBtn.append(createDownArrowIconSvg());
        scrollBottomBtn.addEventListener('click', () => {
            viewport.scrollTo({ top: viewport.scrollHeight, behavior: 'smooth' });
            scrollBottomBtn.hidden = true;
        });
        viewport.insertAdjacentElement('afterend', scrollBottomBtn);

        function syncScrollBottomBtn() {
            const dist = viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight;
            scrollBottomBtn.hidden = dist <= 120;
        }

        viewport.addEventListener('scroll', syncScrollBottomBtn, { passive: true });

        const citationPopover = document.createElement('div');
        citationPopover.className = 'doc-citation-popover';
        citationPopover.setAttribute('role', 'tooltip');
        citationPopover.hidden = true;
        root.append(citationPopover);

        let activeCitationTarget = null;
        function hideCitationPopover() {
            activeCitationTarget = null;
            citationPopover.hidden = true;
            citationPopover.replaceChildren();
        }

        function showCitationPopover(anchor) {
            const title = anchor.dataset.citationTitle || '';
            if (!title) return;
            activeCitationTarget = anchor;

            const topRow = document.createElement('div');
            topRow.className = 'doc-citation-popover-top';
            const badgePill = document.createElement('span');
            badgePill.className = 'doc-citation-popover-badge';
            badgePill.textContent = anchor.dataset.citationBadge || '';
            topRow.append(badgePill);

            const titleEl = document.createElement('div');
            titleEl.className = 'doc-citation-popover-title';
            titleEl.textContent = title;

            citationPopover.replaceChildren(topRow, titleEl);

            const pathText = anchor.dataset.citationPath || '';
            if (pathText) {
                const pathEl = document.createElement('div');
                pathEl.className = 'doc-citation-popover-path';
                pathEl.textContent = pathText;
                citationPopover.append(pathEl);
            }

            citationPopover.style.visibility = 'hidden';
            citationPopover.hidden = false;
            const rect = anchor.getBoundingClientRect();
            const popRect = citationPopover.getBoundingClientRect();
            const gap = 8;
            let top = rect.top - popRect.height - gap;
            if (top < 12) {
                top = rect.bottom + gap;
            }
            const rawLeft = rect.left + (rect.width / 2) - (popRect.width / 2);
            const left = Math.max(12, Math.min(rawLeft, window.innerWidth - popRect.width - 12));
            citationPopover.style.top = `${Math.round(top)}px`;
            citationPopover.style.left = `${Math.round(left)}px`;
            citationPopover.style.visibility = '';
        }

        messagesEl.addEventListener('mouseover', event => {
            const target = event.target instanceof Element ? event.target.closest('.doc-inline-citation') : null;
            if (target && target !== activeCitationTarget) {
                showCitationPopover(target);
            }
        });

        messagesEl.addEventListener('mouseout', event => {
            if (!activeCitationTarget) return;
            const related = event.relatedTarget instanceof Element ? event.relatedTarget.closest('.doc-inline-citation') : null;
            if (related !== activeCitationTarget) {
                hideCitationPopover();
            }
        });

        messagesEl.addEventListener('focusin', event => {
            const target = event.target instanceof Element ? event.target.closest('.doc-inline-citation') : null;
            if (target) showCitationPopover(target);
        });

        messagesEl.addEventListener('focusout', event => {
            if (activeCitationTarget && event.target === activeCitationTarget) {
                hideCitationPopover();
            }
        });

        viewport.addEventListener('scroll', hideCitationPopover, { passive: true });
        window.addEventListener('resize', hideCitationPopover, { passive: true });

        function setStatusBanner(text, showSignIn = false, showRetry = false) {
            if (!statusEl) return;
            statusEl.replaceChildren();
            if (!text) {
                statusEl.hidden = true;
                return;
            }
            const textNode = document.createElement('span');
            textNode.className = 'doc-assistant-status-text';
            textNode.textContent = text;
            statusEl.append(textNode);
            if (showSignIn) {
                const loginHref = resolveSameOriginUrl(form.dataset.loginUrl);
                if (loginHref) {
                    const link = document.createElement('a');
                    link.className = 'doc-assistant-status-link';
                    link.href = loginHref;
                    link.textContent = form.dataset.signInLabel || 'Sign in';
                    statusEl.append(link);
                }
            }
            if (showRetry && lastSubmittedPrompt && !busy) {
                const retryBtn = document.createElement('button');
                retryBtn.type = 'button';
                retryBtn.className = 'doc-assistant-retry-btn';
                retryBtn.setAttribute('aria-label', 'Retry');
                retryBtn.title = 'Retry';
                retryBtn.append(createRetryIconSvg());
                retryBtn.addEventListener('click', () => {
                    const prompt = lastSubmittedPrompt;
                    if (!prompt || busy) return;
                    void submitQuestion(prompt);
                });
                statusEl.append(retryBtn);
            }
            statusEl.hidden = false;
        }

        function setBusy(nextBusy, cancelling = false) {
            busy = nextBusy;
            isCancelling = nextBusy && cancelling;
            root.classList.toggle('is-busy', busy);
            sendBtn.hidden = busy;
            stopBtn.hidden = !busy;
            stopBtn.disabled = !busy || !conversationId || isCancelling;
            updateSendDisabled();
            if (!busy) {
                liveEl.hidden = true;
                liveEl.dataset.liveSig = '';
                liveEl.replaceChildren();
            }
            syncWelcomeVisibility();
        }

        function syncWelcomeVisibility() {
            if (!welcome) return;
            const hasMessages = messagesEl.children.length > 0;
            welcome.hidden = hasMessages || busy;
        }

        function isNearBottom() {
            return viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight < 88;
        }

        function scrollToBottom(force = false) {
            if (force || isNearBottom()) {
                viewport.scrollTop = viewport.scrollHeight;
            }
            syncScrollBottomBtn();
        }

        function createSearchIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('width', '14');
            svg.setAttribute('height', '14');
            svg.setAttribute('fill', 'none');
            const circle = document.createElementNS(ns, 'circle');
            circle.setAttribute('cx', '7.2');
            circle.setAttribute('cy', '7.2');
            circle.setAttribute('r', '4.6');
            circle.setAttribute('stroke', 'currentColor');
            circle.setAttribute('stroke-width', '1.5');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M10.7 10.7L13.8 13.8');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.5');
            path.setAttribute('stroke-linecap', 'round');
            svg.append(circle, path);
            return svg;
        }

        function createBookIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('width', '14');
            svg.setAttribute('height', '14');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M2.5 3.5C4.2 2.9 6.1 3.1 8 4.2C9.9 3.1 11.8 2.9 13.5 3.5V12.5C11.8 11.9 9.9 12.1 8 13.2C6.1 12.1 4.2 11.9 2.5 12.5V3.5Z');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.4');
            path.setAttribute('stroke-linejoin', 'round');
            const spine = document.createElementNS(ns, 'path');
            spine.setAttribute('d', 'M8 4.2V13.2');
            spine.setAttribute('stroke', 'currentColor');
            spine.setAttribute('stroke-width', '1.3');
            svg.append(path, spine);
            return svg;
        }

        function createCheckIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M3.5 8.4L6.6 11.4L12.5 4.8');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.8');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        function createWarnIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const line = document.createElementNS(ns, 'path');
            line.setAttribute('d', 'M8 4.4V8.8');
            line.setAttribute('stroke', 'currentColor');
            line.setAttribute('stroke-width', '1.8');
            line.setAttribute('stroke-linecap', 'round');
            const dot = document.createElementNS(ns, 'circle');
            dot.setAttribute('cx', '8');
            dot.setAttribute('cy', '11.4');
            dot.setAttribute('r', '1');
            dot.setAttribute('fill', 'currentColor');
            svg.append(line, dot);
            return svg;
        }

        function extractTimelineSteps(events, isLive) {
            const accepted = filterCuratedEvents(events);
            const steps = [];
            const byCallId = new Map();
            const seenDocs = new Map();

            const registerCitations = (citations, targetStep) => {
                for (const cit of citations || []) {
                    if (cit?.Label && !seenDocs.has(cit.Label)) {
                        seenDocs.set(cit.Label, cit);
                    }
                    if (cit?.Title && targetStep && !targetStep.docTitle) {
                        targetStep.docTitle = cit.Title;
                    }
                }
            };

            for (const ev of accepted) {
                const args = ev.Arguments || {};
                const query = typeof args.query === 'string' && args.query.trim() ? args.query.trim() : null;
                const path = typeof args.path === 'string' && args.path.trim()
                    ? args.path.trim()
                    : (typeof args.slug === 'string' && args.slug.trim() ? args.slug.trim() : null);
                const section = typeof args.section === 'string' && args.section.trim() ? args.section.trim() : null;
                const callId = typeof ev.ToolCallId === 'string' && ev.ToolCallId ? ev.ToolCallId : null;

                if (ev.Kind === 'ToolCall') {
                    const step = {
                        toolName: ev.ToolName || '',
                        query,
                        path,
                        section,
                        docTitle: null,
                        resultCount: null,
                        status: isLive ? 'active' : 'done'
                    };
                    steps.push(step);
                    if (callId) byCallId.set(callId, step);
                } else if (ev.Kind === 'ToolExecution') {
                    let step = callId ? byCallId.get(callId) : null;
                    if (!step) {
                        for (let i = steps.length - 1; i >= 0; i--) {
                            if (steps[i].status === 'active' && (!ev.ToolName || steps[i].toolName === ev.ToolName)) {
                                step = steps[i];
                                break;
                            }
                        }
                    }
                    if (!step) {
                        step = {
                            toolName: ev.ToolName || '',
                            query,
                            path,
                            section,
                            docTitle: null,
                            resultCount: null,
                            status: isLive ? 'active' : 'done'
                        };
                        steps.push(step);
                        if (callId) byCallId.set(callId, step);
                    }
                    if (query && !step.query) step.query = query;
                    if (path && !step.path) step.path = path;
                    if (section && !step.section) step.section = section;
                    if (typeof ev.ResultCount === 'number') step.resultCount = ev.ResultCount;
                    if (ev.Status === 'Started') {
                        step.status = 'active';
                    } else if (ev.Status === 'Succeeded') {
                        step.status = (ev.ResultCount === 0) ? 'warn' : 'done';
                        registerCitations(ev.Citations, step);
                    } else if (ev.Status === 'Failed' || ev.Status === 'Deferred') {
                        step.status = 'warn';
                    }
                }
            }

            return { accepted, steps, seenDocs };
        }

        function formatTimelineStepText(step) {
            if (step.query) {
                return `${form.dataset.trailQuery || 'Query'}: “${step.query}”`;
            }
            if (step.docTitle) {
                return step.section ? `${step.docTitle} · ${step.section}` : step.docTitle;
            }
            if (step.path) {
                return step.section ? `${step.path} · ${step.section}` : step.path;
            }
            return (step.toolName || form.dataset.searching || 'Tool').replace(/_/g, ' ');
        }

        function renderTimelineList(steps, activeTrailingText = null) {
            const list = document.createElement('ol');
            list.className = 'doc-timeline';

            for (const step of steps) {
                const li = document.createElement('li');
                li.className = `doc-timeline-step is-${step.status}`;

                const dot = document.createElement('span');
                dot.className = 'doc-timeline-dot';
                if (step.status === 'done') {
                    dot.append(createCheckIconSvg());
                } else if (step.status === 'warn') {
                    dot.append(createWarnIconSvg());
                } else {
                    const spinner = document.createElement('span');
                    spinner.className = 'doc-timeline-spinner';
                    dot.append(spinner);
                }

                const content = document.createElement('span');
                content.className = 'doc-timeline-text';
                content.textContent = formatTimelineStepText(step);

                li.append(dot, content);

                if (typeof step.resultCount === 'number') {
                    const meta = document.createElement('span');
                    meta.className = 'doc-timeline-meta';
                    meta.textContent = step.resultCount === 0
                        ? (form.dataset.trailNoMatch || '0')
                        : String(step.resultCount);
                    li.append(meta);
                }

                list.append(li);
            }

            if (activeTrailingText) {
                const li = document.createElement('li');
                li.className = 'doc-timeline-step is-active';
                const dot = document.createElement('span');
                dot.className = 'doc-timeline-dot';
                const spinner = document.createElement('span');
                spinner.className = 'doc-timeline-spinner';
                dot.append(spinner);
                const content = document.createElement('span');
                content.className = 'doc-timeline-text';
                content.textContent = activeTrailingText;
                li.append(dot, content);
                list.append(li);
            }

            return list;
        }

        function buildCompletedTrail(events) {
            const { steps, seenDocs } = extractTimelineSteps(events, false);
            if (steps.length === 0 && seenDocs.size === 0) return null;

            const details = document.createElement('details');
            details.className = 'doc-trail-details';

            const summary = document.createElement('summary');
            summary.className = 'doc-trail-summary';
            summary.append(createBookIconSvg());

            const summaryLabel = document.createElement('span');
            summaryLabel.textContent = seenDocs.size > 0
                ? `${form.dataset.trailReviewed} (${seenDocs.size})`
                : `${form.dataset.trailSearched} (${steps.length})`;
            summary.append(summaryLabel);

            const ns = 'http://www.w3.org/2000/svg';
            const chevron = document.createElementNS(ns, 'svg');
            chevron.setAttribute('viewBox', '0 0 16 16');
            chevron.setAttribute('fill', 'none');
            chevron.setAttribute('class', 'doc-trail-chevron');
            const chevPath = document.createElementNS(ns, 'path');
            chevPath.setAttribute('d', 'M4.5 6.2L8 9.7L11.5 6.2');
            chevPath.setAttribute('stroke', 'currentColor');
            chevPath.setAttribute('stroke-width', '1.5');
            chevPath.setAttribute('stroke-linecap', 'round');
            chevPath.setAttribute('stroke-linejoin', 'round');
            chevron.append(chevPath);
            summary.append(chevron);

            details.append(summary);

            const body = document.createElement('div');
            body.className = 'doc-trail-body';

            if (steps.length > 0) {
                body.append(renderTimelineList(steps));
            }

            if (seenDocs.size > 0) {
                const docsWrap = document.createElement('div');
                docsWrap.className = 'doc-live-docs-grid';
                for (const cit of seenDocs.values()) {
                    const href = resolveSameOriginUrl(cit.Url);
                    const row = document.createElement(href ? 'a' : 'div');
                    row.className = 'doc-source-chip';
                    if (href) row.href = href;
                    const badge = document.createElement('span');
                    badge.className = 'doc-source-badge';
                    badge.textContent = cit.Label;
                    const title = document.createElement('span');
                    title.className = 'doc-source-title';
                    title.textContent = cit.Title || cit.Label;
                    row.append(badge, title);
                    docsWrap.append(row);
                }
                body.append(docsWrap);
            } else if (steps.length === 0) {
                const emptyNote = document.createElement('div');
                emptyNote.className = 'text-muted';
                emptyNote.textContent = form.dataset.trailNoMatch || '';
                body.append(emptyNote);
            }

            details.append(body);
            return details;
        }

        function createMessageElement(message, isOptimistic = false) {
            const wrapper = document.createElement('article');
            const isAssistant = message.Role === 'assistant';
            wrapper.className = `doc-msg ${isAssistant ? 'doc-msg-assistant' : 'doc-msg-user'}`;
            if (isOptimistic) {
                wrapper.dataset.optimistic = 'true';
            }

            const bubble = document.createElement('div');
            bubble.className = 'doc-msg-bubble';

            if (isAssistant) {
                const trail = buildCompletedTrail(message.ProcessEvents);
                if (trail) {
                    bubble.append(trail);
                }

                const contentEl = document.createElement('div');
                contentEl.className = 'markdown-content doc-assistant-markdown';
                renderMarkdownSafe(contentEl, message.Content || '');
                upgradeInlineCitations(contentEl, message.Citations);
                bubble.append(contentEl);

                const validCitations = [];
                for (const citation of message.Citations || []) {
                    const href = resolveSameOriginUrl(citation?.Url);
                    if (href && citation?.Label) {
                        validCitations.push({ label: citation.Label, title: citation.Title || citation.Label, href });
                    }
                }

                if (validCitations.length > 0) {
                    const sourcesRow = document.createElement('div');
                    sourcesRow.className = 'doc-assistant-sources';
                    sourcesRow.setAttribute('aria-label', form.dataset.sourcesLabel || 'Sources');
                    for (const cit of validCitations) {
                        const chip = document.createElement('a');
                        chip.className = 'doc-source-chip';
                        chip.href = cit.href;
                        chip.title = cit.title;
                        const badge = document.createElement('span');
                        badge.className = 'doc-source-badge';
                        badge.textContent = cit.label;
                        const title = document.createElement('span');
                        title.className = 'doc-source-title';
                        title.textContent = cit.title;
                        chip.append(badge, title);
                        sourcesRow.append(chip);
                    }
                    bubble.append(sourcesRow);
                }

                if (message.Content && message.Content.trim().length > 0) {
                    const actionsRow = document.createElement('div');
                    actionsRow.className = 'doc-msg-actions';
                    const copyBtn = document.createElement('button');
                    copyBtn.type = 'button';
                    copyBtn.className = 'doc-msg-copy-btn';
                    copyBtn.setAttribute('aria-label', 'Copy');
                    copyBtn.title = 'Copy';
                    copyBtn.append(createCopyIconSvg());
                    copyBtn.addEventListener('click', async () => {
                        try {
                            await navigator.clipboard.writeText(message.Content || '');
                            copyBtn.classList.add('is-copied');
                            copyBtn.replaceChildren(createCheckIconSvg());
                            window.setTimeout(() => {
                                copyBtn.classList.remove('is-copied');
                                copyBtn.replaceChildren(createCopyIconSvg());
                            }, 1800);
                        } catch {
                            // Clipboard permission denied.
                        }
                    });
                    actionsRow.append(copyBtn);
                    bubble.append(actionsRow);
                }
            } else {
                bubble.textContent = message.Content || '';
            }

            wrapper.append(bubble);
            return wrapper;
        }

        function messageSignature(msg) {
            const citSig = (msg.Citations || []).map(c => `${c.Label}:${c.Url}`).join('|');
            const evCount = (msg.ProcessEvents || []).length;
            return `${msg.Role}::${evCount}::${citSig}::${msg.Content || ''}`;
        }

        function syncMessages(serverMessages) {
            const stickToBottom = isNearBottom();
            const list = serverMessages || [];
            const hadStreamingEl = Boolean(streamingEl && streamingEl.parentNode === messagesEl);
            if (hadStreamingEl) {
                streamingEl.remove();
            }

            for (const optimistic of messagesEl.querySelectorAll('[data-optimistic="true"]')) {
                optimistic.remove();
            }

            while (messagesEl.children.length > list.length) {
                messagesEl.lastElementChild.remove();
            }

            for (let i = 0; i < list.length; i++) {
                const msg = list[i];
                const sig = messageSignature(msg);
                const existing = messagesEl.children[i];
                if (existing && existing.dataset.msgSig === sig) {
                    continue;
                }
                const built = createMessageElement(msg, false);
                built.dataset.msgSig = sig;
                if (existing) {
                    messagesEl.replaceChild(built, existing);
                } else {
                    messagesEl.append(built);
                }
            }

            if (hadStreamingEl && streamingEl && streamingText) {
                messagesEl.append(streamingEl);
            }

            for (let i = list.length - 1; i >= 0; i--) {
                if (list[i]?.Role === 'user' && typeof list[i].Content === 'string' && list[i].Content.trim()) {
                    lastSubmittedPrompt = list[i].Content.trim();
                    break;
                }
            }

            syncWelcomeVisibility();
            if (stickToBottom) {
                scrollToBottom(true);
            } else {
                syncScrollBottomBtn();
            }
        }

        function renderLiveStage(activeEvents) {
            if (!busy) {
                liveEl.hidden = true;
                return;
            }

            const accepted = filterCuratedEvents(activeEvents);
            const sig = `${isCancelling ? 'cancel' : 'run'}::` +
                accepted.map(e => `${e.Sequence || 0}:${e.Kind}:${e.Status}:${e.ResultCount ?? ''}`).join(',');

            if (!liveEl.hidden && liveEl.dataset.liveSig === sig) {
                return;
            }

            const stickToBottom = isNearBottom();
            liveEl.dataset.liveSig = sig;
            liveEl.hidden = false;
            liveEl.replaceChildren();

            let headlineText = hasCurrentDoc
                ? form.dataset.thinkingContext
                : form.dataset.thinkingGeneral;

            if (isCancelling) {
                headlineText = form.dataset.cancelling;
            } else if (accepted.length > 0) {
                const latest = accepted[accepted.length - 1];
                if (latest.Kind === 'ToolCall' || latest.Status === 'Started') {
                    headlineText = form.dataset.searching;
                } else if (latest.Kind === 'ToolExecution' && latest.Status === 'Succeeded') {
                    headlineText = (latest.ResultCount || 0) > 0
                        ? form.dataset.readingDocs
                        : form.dataset.broadening;
                }
            }

            const header = document.createElement('div');
            header.className = 'doc-live-header';

            const pulseIcon = document.createElement('span');
            pulseIcon.className = 'doc-live-pulse-icon';
            pulseIcon.append(accepted.some(e => e.Status === 'Succeeded' && (e.ResultCount || 0) > 0)
                ? createBookIconSvg()
                : createSearchIconSvg());

            const headline = document.createElement('span');
            headline.className = 'doc-live-headline';
            headline.textContent = headlineText || '';

            header.append(pulseIcon, headline);
            liveEl.append(header);

            const progress = document.createElement('div');
            progress.className = 'doc-live-progress';
            liveEl.append(progress);

            const { steps, seenDocs } = extractTimelineSteps(activeEvents, true);
            if (steps.length > 0 || seenDocs.size > 0) {
                const stream = document.createElement('div');
                stream.className = 'doc-live-stream';

                const hasActiveStep = steps.some(s => s.status === 'active');
                const trailingText = (!hasActiveStep && !isCancelling && headlineText) ? headlineText : null;
                if (steps.length > 0) {
                    stream.append(renderTimelineList(steps, trailingText));
                }

                const liveDocs = Array.from(seenDocs.values());
                if (liveDocs.length > 0) {
                    const docsGrid = document.createElement('div');
                    docsGrid.className = 'doc-live-docs-grid';
                    liveDocs.forEach((cit, idx) => {
                        const href = resolveSameOriginUrl(cit.Url);
                        const card = document.createElement(href ? 'a' : 'div');
                        card.className = 'doc-live-doc-card';
                        card.style.animationDelay = `${Math.min(idx * 65, 260)}ms`;
                        if (href) card.href = href;
                        const badge = document.createElement('span');
                        badge.className = 'doc-source-badge';
                        badge.textContent = cit.Label;
                        const title = document.createElement('span');
                        title.className = 'doc-source-title';
                        title.textContent = cit.Title || cit.Label;
                        card.append(badge, title);
                        docsGrid.append(card);
                    });
                    stream.append(docsGrid);
                }

                liveEl.append(stream);
            }

            if (stickToBottom) {
                scrollToBottom(true);
            }
        }

        let activeEventSource = null;
        let streamingEl = null;
        let streamingContentEl = null;
        let streamingText = '';
        let streamingRenderScheduled = false;

        function closeStream() {
            if (activeEventSource) {
                activeEventSource.close();
                activeEventSource = null;
            }
        }

        function clearStreamingBubble() {
            streamingText = '';
            streamingRenderScheduled = false;
            if (streamingEl) {
                streamingEl.remove();
                streamingEl = null;
                streamingContentEl = null;
            }
        }

        function ensureStreamingBubble() {
            if (streamingEl && streamingEl.isConnected) return streamingContentEl;
            const wrapper = document.createElement('article');
            wrapper.className = 'doc-msg doc-msg-assistant doc-msg-streaming';
            wrapper.dataset.streaming = 'true';
            const bubble = document.createElement('div');
            bubble.className = 'doc-msg-bubble';
            const content = document.createElement('div');
            content.className = 'markdown-content doc-assistant-markdown';
            bubble.append(content);
            wrapper.append(bubble);
            messagesEl.append(wrapper);
            streamingEl = wrapper;
            streamingContentEl = content;
            syncWelcomeVisibility();
            return content;
        }

        function flushStreamingRender() {
            streamingRenderScheduled = false;
            if (!streamingText) {
                clearStreamingBubble();
                return;
            }
            const stickToBottom = isNearBottom();
            const content = ensureStreamingBubble();
            renderMarkdownSafe(content, streamingText);
            if (stickToBottom) {
                scrollToBottom(true);
            }
        }

        function applyStreamingDelta(delta, reset) {
            if (reset) {
                if (!delta) {
                    clearStreamingBubble();
                    return;
                }
                streamingText = '';
            }
            if (!delta) return;
            streamingText += delta;
            if (!streamingRenderScheduled) {
                streamingRenderScheduled = true;
                window.requestAnimationFrame(flushStreamingRender);
            }
        }

        function applySnapshot(state, currentGeneration) {
            if (currentGeneration !== generation || state.Version < version) return;

            const wasBusy = busy;
            version = state.Version;
            syncMessages(state.Messages);

            if (state.State === 'Thinking' || state.State === 'Cancelling') {
                setStatusBanner('');
                setBusy(true, state.State === 'Cancelling');
                renderLiveStage(state.ActiveProcessEvents);
                if (typeof state.StreamingText === 'string' && state.StreamingText.length > streamingText.length) {
                    streamingText = state.StreamingText;
                    flushStreamingRender();
                } else if (streamingEl && streamingEl.isConnected && messagesEl.lastElementChild !== streamingEl) {
                    messagesEl.append(streamingEl);
                }
                return true;
            }

            clearStreamingBubble();
            closeStream();
            setBusy(false);
            void refreshConversations();
            if (state.State === 'Error') {
                setStatusBanner(state.ErrorMessage || form.dataset.error, false, true);
            } else if (state.State === 'Cancelled') {
                setStatusBanner(form.dataset.cancelled, false, true);
            } else {
                setStatusBanner('');
                if (wasBusy && !isOpen) {
                    root.classList.add('has-unread');
                }
            }
            return false;
        }

        function openStream(currentGeneration) {
            if (currentGeneration !== generation || !conversationId) return false;
            if (typeof window.EventSource !== 'function' || !form.dataset.stream) return false;
            closeStream();
            window.clearTimeout(timer);

            const streamUrl = `${form.dataset.stream}?conversationId=${encodeURIComponent(conversationId)}`;
            const es = new window.EventSource(streamUrl);
            activeEventSource = es;

            es.addEventListener('delta', event => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                try {
                    const payload = JSON.parse(event.data);
                    applyStreamingDelta(payload.Text || '', payload.Reset === true);
                } catch {
                    // Ignore malformed delta frames.
                }
            });

            es.addEventListener('snapshot', event => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                try {
                    const state = JSON.parse(event.data);
                    const stillRunning = applySnapshot(state, currentGeneration);
                    if (!stillRunning) {
                        closeStream();
                    }
                } catch {
                    // Ignore malformed snapshot frames.
                }
            });

            es.onerror = () => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                closeStream();
                if (busy) {
                    delay = 900;
                    schedule(currentGeneration);
                }
            };
            return true;
        }

        function schedule(currentGeneration) {
            window.clearTimeout(timer);
            timer = window.setTimeout(() => poll(currentGeneration), delay);
        }

        async function poll(currentGeneration, isInitialHydration = false) {
            if (currentGeneration !== generation || !conversationId) return;
            try {
                const response = await window.fetch(
                    `${form.dataset.status}?conversationId=${encodeURIComponent(conversationId)}`,
                    { cache: 'no-store' }
                );
                if (currentGeneration !== generation) return;

                if ([401, 403, 404].includes(response.status) || response.redirected) {
                    closeStream();
                    clearStreamingBubble();
                    conversationId = null;
                    version = -1;
                    saveState();
                    setBusy(false);
                    void refreshConversations();
                    if (!isInitialHydration) {
                        setStatusBanner(form.dataset.lost);
                    }
                    return;
                }

                if (!response.ok) throw new Error('status');
                const state = await response.json();
                const stillRunning = applySnapshot(state, currentGeneration);
                if (stillRunning) {
                    if (!activeEventSource && !openStream(currentGeneration)) {
                        delay = 900;
                        schedule(currentGeneration);
                    }
                }
            } catch {
                if (currentGeneration === generation && busy) {
                    setStatusBanner(form.dataset.retrying);
                    delay = Math.min(delay * 2, 10000);
                    schedule(currentGeneration);
                }
            }
        }

        async function submitQuestion(rawQuestion) {
            const question = (rawQuestion || '').trim();
            if (busy || question.length === 0 || question.length > 2000) return;

            lastSubmittedPrompt = question;
            setHistoryOpen(false);
            const currentGeneration = ++generation;
            setStatusBanner('');

            const optimisticEl = createMessageElement({ Role: 'user', Content: question }, true);
            messagesEl.append(optimisticEl);
            input.value = '';
            autoResizeTextarea();
            setBusy(true, false);
            renderLiveStage([]);
            scrollToBottom(true);

            try {
                const response = await window.fetch(form.dataset.send, {
                    method: 'POST',
                    headers,
                    body: JSON.stringify({
                        Message: question,
                        ConversationId: conversationId,
                        CurrentDocumentPath: hasCurrentDoc ? currentDocPath : null
                    })
                });
                if (currentGeneration !== generation) return;
                if (response.redirected) throw new Error('authentication');

                const result = await response.json();
                if (!response.ok) {
                    optimisticEl.remove();
                    input.value = question;
                    autoResizeTextarea();
                    setBusy(false);
                    setStatusBanner(result.ErrorMessage || form.dataset.error, result.SignInSuggested === true);
                    return;
                }

                conversationId = result.ConversationId;
                saveState();
                void refreshConversations();
                stopBtn.disabled = false;
                clearStreamingBubble();
                if (!openStream(currentGeneration)) {
                    delay = 450;
                    await poll(currentGeneration, false);
                }
            } catch {
                if (currentGeneration === generation) {
                    optimisticEl.remove();
                    input.value = question;
                    autoResizeTextarea();
                    setBusy(false);
                    setStatusBanner(form.dataset.error, false, true);
                }
            }
        }

        toggleBtn.addEventListener('click', () => setOpen(!isOpen));
        expandBtn?.addEventListener('click', () => setExpanded(!isExpanded));
        minimizeBtn?.addEventListener('click', () => setOpen(false));
        backdrop?.addEventListener('click', () => setOpen(false));

        historyBtn?.addEventListener('click', event => {
            event.stopPropagation();
            setHistoryOpen(!historyOpen);
        });

        document.addEventListener('click', event => {
            if (!historyOpen || !historyPopover || !historyBtn) return;
            const target = event.target;
            if (target instanceof Node && !historyPopover.contains(target) && !historyBtn.contains(target)) {
                setHistoryOpen(false);
            }
        });

        document.addEventListener('keydown', event => {
            if (event.key === 'Escape' && isOpen) {
                if (historyOpen) {
                    setHistoryOpen(false);
                    historyBtn?.focus();
                    return;
                }
                setOpen(false);
                toggleBtn.focus();
            }
        });

        input.addEventListener('input', autoResizeTextarea);
        input.addEventListener('keydown', event => {
            if (event.key === 'Enter' && !event.shiftKey) {
                event.preventDefault();
                if (!busy && input.value.trim().length > 0) {
                    void submitQuestion(input.value);
                }
            }
        });

        form.addEventListener('submit', event => {
            event.preventDefault();
            void submitQuestion(input.value);
        });

        for (const chip of root.querySelectorAll('[data-starter-prompt]')) {
            chip.addEventListener('click', () => {
                const prompt = chip.getAttribute('data-starter-prompt') || '';
                if (prompt) {
                    void submitQuestion(prompt);
                }
            });
        }

        stopBtn.addEventListener('click', async () => {
            if (!conversationId || !busy || isCancelling) return;
            setBusy(true, true);
            renderLiveStage([]);
            const currentGeneration = generation;
            try {
                const response = await window.fetch(
                    `${form.dataset.cancel}?conversationId=${encodeURIComponent(conversationId)}`,
                    { method: 'POST', headers }
                );
                if (currentGeneration !== generation) return;
                if (!response.ok || response.redirected) throw new Error('cancel');
                delay = 400;
                schedule(currentGeneration);
            } catch {
                if (currentGeneration === generation) {
                    setBusy(true, false);
                    setStatusBanner(form.dataset.error, false, true);
                }
            }
        });

        resetBtn?.addEventListener('click', () => {
            lastSubmittedPrompt = '';
            setHistoryOpen(false);
            if (busy && conversationId) {
                stopBtn.click();
            }
            generation++;
            closeStream();
            clearStreamingBubble();
            window.clearTimeout(timer);
            conversationId = null;
            version = -1;
            saveState();
            messagesEl.replaceChildren();
            setStatusBanner('');
            setBusy(false);
            input.value = '';
            autoResizeTextarea();
            syncWelcomeVisibility();
            updateHistoryBadge();
            void refreshConversations();
            input.focus();
        });

        // Initial cross-page mount hydration & mid-generation automatic resume
        updateSendDisabled();
        const saved = loadSavedState();
        if (saved.isExpanded) {
            setExpanded(true, { instant: true, persist: false });
        }
        if (saved.isOpen) {
            setOpen(true, { instant: true, skipFocus: true });
        }
        if (saved.conversationId) {
            conversationId = saved.conversationId;
            const currentGeneration = ++generation;
            void poll(currentGeneration, true);
        }
    }

    /* ======================================================================
       2. Standalone /Agent Fallback Page (#agent-form)
       ====================================================================== */
    function initStandaloneFallback(form) {
        const input = form.querySelector('textarea');
        const send = document.getElementById('agent-send');
        const stop = document.getElementById('agent-cancel');
        const reset = document.getElementById('agent-new');
        const output = document.getElementById('agent-chat');
        const status = document.getElementById('agent-status');
        if (!input || !send || !stop || !reset || !output || !status) return;

        const configured = !send.disabled;
        const token = form.querySelector('input[name="__RequestVerificationToken"]')?.value || '';
        const headers = { 'Content-Type': 'application/json', RequestVerificationToken: token };
        let id = null;
        let generation = 0;
        let version = -1;
        let timer = null;
        let delay = 1000;
        let busy = false;

        function setBusy(value) {
            busy = value;
            send.disabled = value || !configured;
            stop.disabled = !value || !id;
        }

        function setStatus(message, showSignIn = false) {
            status.replaceChildren();
            if (!message) return;
            status.append(document.createTextNode(message));
            if (showSignIn) {
                const loginHref = resolveSameOriginUrl(form.dataset.loginUrl);
                if (loginHref) {
                    status.append(document.createTextNode(' '));
                    const link = document.createElement('a');
                    link.href = loginHref;
                    link.textContent = form.dataset.signInLabel || 'Sign in';
                    status.append(link);
                }
            }
        }

        function createActivity(events, open) {
            const accepted = filterCuratedEvents(events);
            if (accepted.length === 0) return null;

            const details = document.createElement('details');
            details.className = 'mt-3 small text-muted';
            details.open = open;
            const summary = document.createElement('summary');
            summary.textContent = open
                ? `${form.dataset.activityLive} (${accepted.length})`
                : `${form.dataset.activitySummary} (${accepted.length})`;
            details.append(summary);
            const list = document.createElement('ol');
            list.className = 'mb-0 mt-2 ps-3';

            for (const event of accepted) {
                const item = document.createElement('li');
                if (event.Kind === 'ToolCall') {
                    item.textContent = `${form.dataset.activityToolCall}: ${event.ToolName || ''}`;
                    if (event.Arguments && typeof event.Arguments.query === 'string') {
                        const parameters = document.createElement('div');
                        parameters.className = 'mb-0 mt-1 text-break';
                        parameters.textContent = `${form.dataset.activityQuery}: ${event.Arguments.query}`;
                        item.append(parameters);
                    }
                } else if (event.Status === 'Started') {
                    item.textContent = form.dataset.activityToolStarted;
                } else if (event.Status === 'Succeeded') {
                    item.textContent = form.dataset.activityToolSucceeded;
                    if (Number.isInteger(event.ResultCount)) {
                        const countLine = document.createElement('div');
                        countLine.textContent = `${form.dataset.activityResultCount}: ${event.ResultCount}`;
                        item.append(countLine);
                    }
                    for (const citation of event.Citations || []) {
                        const source = document.createElement('div');
                        source.textContent = `${citation.Label || ''} ${citation.Title || ''}`.trim();
                        item.append(source);
                    }
                } else if (event.Status === 'Deferred') {
                    item.textContent = form.dataset.activityToolDeferred;
                } else {
                    item.textContent = form.dataset.activityToolFailed;
                }
                list.append(item);
            }

            details.append(list);
            return details;
        }

        function render(messages, activeEvents) {
            output.replaceChildren();
            for (const message of messages || []) {
                const block = document.createElement('section');
                block.className = 'border rounded p-3 mb-3 text-break';
                const content = document.createElement('div');
                if (message.Role === 'assistant') {
                    content.className = 'markdown-content';
                    renderMarkdownSafe(content, message.Content || '');
                } else {
                    content.style.whiteSpace = 'pre-wrap';
                    content.textContent = message.Content;
                    block.className += ' bg-body-tertiary';
                }
                block.append(content);

                for (const citation of message.Citations || []) {
                    const href = resolveSameOriginUrl(citation.Url);
                    if (!href) continue;
                    const item = document.createElement('div');
                    const link = document.createElement('a');
                    link.href = href;
                    link.textContent = `${citation.Label} ${citation.Title}`;
                    item.append(link);
                    block.append(item);
                }

                const activity = createActivity(message.ProcessEvents, false);
                if (activity) block.append(activity);
                output.append(block);
            }

            const active = createActivity(activeEvents, true);
            if (active) {
                const block = document.createElement('section');
                block.className = 'border rounded p-3 mb-3 text-break bg-body-tertiary';
                block.append(active);
                output.append(block);
            }
        }

        function schedule(currentGeneration) {
            window.clearTimeout(timer);
            timer = window.setTimeout(() => poll(currentGeneration), delay);
        }

        async function poll(currentGeneration) {
            if (currentGeneration !== generation || !id) return;
            try {
                const response = await window.fetch(`${form.dataset.status}?conversationId=${encodeURIComponent(id)}`, { cache: 'no-store' });
                if (currentGeneration !== generation) return;
                if ([401, 403, 404].includes(response.status) || response.redirected) {
                    setStatus(form.dataset.lost);
                    setBusy(false);
                    return;
                }
                if (!response.ok) throw new Error('status');
                const state = await response.json();
                if (currentGeneration !== generation || state.Version < version) return;
                if (state.Version >= version) {
                    version = state.Version;
                    render(state.Messages, state.ActiveProcessEvents);
                    setStatus(state.ErrorMessage || ({
                        Thinking: form.dataset.thinking,
                        Cancelling: form.dataset.cancelling,
                        Cancelled: form.dataset.cancelled,
                        Completed: form.dataset.completed
                    })[state.State] || form.dataset.error);
                }
                if (['Completed', 'Error', 'Cancelled'].includes(state.State)) {
                    setBusy(false);
                    return;
                }
                delay = 1500;
                schedule(currentGeneration);
            } catch {
                if (currentGeneration === generation) {
                    setStatus(form.dataset.retrying);
                    delay = Math.min(delay * 2, 15000);
                    schedule(currentGeneration);
                }
            }
        }

        input.addEventListener('keydown', event => {
            if (event.key === 'Enter' && !event.shiftKey) {
                event.preventDefault();
                form.requestSubmit();
            }
        });

        form.addEventListener('submit', async event => {
            event.preventDefault();
            if (busy || !form.reportValidity()) return;
            const currentGeneration = ++generation;
            setBusy(true);
            setStatus(form.dataset.thinking);
            reset.disabled = true;
            try {
                const response = await window.fetch(form.dataset.send, {
                    method: 'POST',
                    headers,
                    body: JSON.stringify({ Message: input.value, ConversationId: id })
                });
                if (currentGeneration !== generation) return;
                if (response.redirected) throw new Error('authentication');
                const result = await response.json();
                if (!response.ok) {
                    setStatus(result.ErrorMessage || form.dataset.error, result.SignInSuggested === true);
                    setBusy(false);
                    return;
                }
                id = result.ConversationId;
                input.value = '';
                stop.disabled = false;
                delay = 1000;
                await poll(currentGeneration);
            } catch {
                if (currentGeneration === generation) {
                    setStatus(form.dataset.error);
                    setBusy(false);
                }
            } finally {
                reset.disabled = false;
            }
        });

        stop.addEventListener('click', async () => {
            if (!id || !busy) return;
            stop.disabled = true;
            const currentGeneration = generation;
            try {
                const response = await window.fetch(`${form.dataset.cancel}?conversationId=${encodeURIComponent(id)}`, {
                    method: 'POST',
                    headers
                });
                if (currentGeneration !== generation) return;
                if (!response.ok || response.redirected) throw new Error('cancel');
                setStatus(form.dataset.cancelling);
                schedule(currentGeneration);
            } catch {
                if (currentGeneration === generation) {
                    setStatus(form.dataset.error);
                    stop.disabled = false;
                }
            }
        });

        reset.addEventListener('click', () => {
            if (busy) {
                stop.click();
                return;
            }
            generation++;
            window.clearTimeout(timer);
            id = null;
            version = -1;
            output.replaceChildren();
            setStatus('');
            input.value = '';
            setBusy(false);
            input.focus();
        });
    }

    const floatingRoot = document.getElementById('doc-assistant-widget');
    if (floatingRoot) {
        initFloatingWidget(floatingRoot);
    }

    const standaloneForm = document.getElementById('agent-form');
    if (standaloneForm) {
        initStandaloneFallback(standaloneForm);
    }
})();
