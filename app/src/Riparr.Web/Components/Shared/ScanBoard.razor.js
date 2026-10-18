// Drag-to-reorder for the drive board. Pointer events rather than HTML5 drag and drop, which never
// fires for touch — the board is used from phones. Only a card's grip handle starts a drag (it has
// touch-action: none, so the rest of the card still scrolls the page), and the cards are only ever
// moved with transforms: the DOM order is Blazor's, so the drop is sent to .NET (Move), which saves the
// order and re-renders, and the transforms are cleared once Blazor has moved the keyed cards into place.
// The handle is also a button: ArrowUp / ArrowDown move the drive one place.

export function init(stack, dotnet) {
    if (!stack || stack._riparrSort) return;

    const cardsOf = () => [...stack.children].filter(c => c.dataset.drive !== undefined);
    let drag = null;
    let settleTimer = 0;
    let refocus = null;

    const clear = cards => {
        stack.classList.add('drive-settling');
        for (const c of cards) c.style.transform = '';
        stack.classList.remove('drive-sorting');
        // Transitions back on once the cleared positions have been painted.
        requestAnimationFrame(() => requestAnimationFrame(() => stack.classList.remove('drive-settling')));
    };

    const move = (drive, to) =>
        dotnet.invokeMethodAsync('Move', Number(drive), to).catch(() => clear(cardsOf()));

    // Blazor moved the cards (this page's drop, a keyboard move, or another page's reorder).
    const observer = new MutationObserver(() => {
        clearTimeout(settleTimer);
        if (!drag) clear(cardsOf());
        if (refocus !== null) {
            stack.querySelector(`[data-drive="${refocus}"] [data-drag-handle]`)?.focus();
            refocus = null;
        }
    });
    observer.observe(stack, { childList: true });

    const onPointerDown = e => {
        const handle = e.target.closest('[data-drag-handle]');
        if (!handle || !stack.contains(handle) || drag || (e.pointerType === 'mouse' && e.button !== 0)) return;
        const cards = cardsOf();
        const card = handle.closest('[data-drive]');
        const from = cards.indexOf(card);
        if (from < 0 || cards.length < 2) return;

        e.preventDefault();
        // Keeps the moves coming to the stack when the pointer leaves it (touch pointers are captured anyway).
        try { handle.setPointerCapture(e.pointerId); } catch { /* not an active pointer */ }
        const rects = cards.map(c => c.getBoundingClientRect());
        const gap = rects[1].top - rects[0].bottom;
        drag = { handle, card, cards, rects, gap, from, to: from, startY: e.clientY, pointerId: e.pointerId };
        clearTimeout(settleTimer);
        stack.classList.add('drive-sorting');
        card.classList.add('drive-dragging');
    };

    const onPointerMove = e => {
        if (!drag || e.pointerId !== drag.pointerId) return;
        const { cards, rects, from, gap } = drag;
        // Kept within the stack, so the card can't be dragged off into the rest of the page.
        const dy = Math.max(rects[0].top - rects[from].top,
            Math.min(rects.at(-1).bottom - rects[from].bottom, e.clientY - drag.startY));
        drag.card.style.transform = `translateY(${dy}px)`;

        // A card gives way once the dragged card's leading edge crosses its middle: the new place is past
        // every card above whose middle is still above the dragged card's top, and every card below whose
        // middle its bottom has reached.
        const top = rects[from].top + dy;
        const bottom = rects[from].bottom + dy;
        let to = 0;
        rects.forEach((r, i) => {
            const m = r.top + r.height / 2;
            if (i < from ? m < top : i > from && m <= bottom) to++;
        });
        drag.to = to;

        const shift = rects[from].height + gap;
        cards.forEach((c, i) => {
            if (i === from) return;
            const offset = i > from && i <= to ? -shift : i < from && i >= to ? shift : 0;
            c.style.transform = offset ? `translateY(${offset}px)` : '';
        });
    };

    const finish = (e, commit) => {
        if (!drag || e.pointerId !== drag.pointerId) return;
        const { card, cards, rects, gap, from, to, handle } = drag;
        drag = null;
        card.classList.remove('drive-dragging');
        if (handle.hasPointerCapture(e.pointerId)) handle.releasePointerCapture(e.pointerId);

        if (!commit || to === from) {
            for (const c of cards) c.style.transform = '';
            stack.classList.remove('drive-sorting');
            return;
        }

        // Snap into the slot it was dropped on, and hold there until Blazor has reordered the cards.
        let slot = 0;
        if (to > from) for (let i = from + 1; i <= to; i++) slot += rects[i].height + gap;
        else for (let i = to; i < from; i++) slot -= rects[i].height + gap;
        card.style.transform = `translateY(${slot}px)`;
        settleTimer = setTimeout(() => clear(cardsOf()), 1500);   // the move was refused or lost
        move(card.dataset.drive, to);
    };

    const onPointerUp = e => finish(e, true);
    const onPointerCancel = e => finish(e, false);

    const onKeyDown = e => {
        if (drag || (e.key !== 'ArrowUp' && e.key !== 'ArrowDown')) return;
        const handle = e.target.closest('[data-drag-handle]');
        if (!handle || !stack.contains(handle)) return;
        e.preventDefault();
        const cards = cardsOf();
        const card = handle.closest('[data-drive]');
        const to = cards.indexOf(card) + (e.key === 'ArrowUp' ? -1 : 1);
        if (to < 0 || to >= cards.length) return;
        refocus = card.dataset.drive;
        move(card.dataset.drive, to);
    };

    stack.addEventListener('pointerdown', onPointerDown);
    stack.addEventListener('pointermove', onPointerMove);
    stack.addEventListener('pointerup', onPointerUp);
    stack.addEventListener('pointercancel', onPointerCancel);
    stack.addEventListener('keydown', onKeyDown);

    stack._riparrSort = () => {
        observer.disconnect();
        clearTimeout(settleTimer);
        stack.removeEventListener('pointerdown', onPointerDown);
        stack.removeEventListener('pointermove', onPointerMove);
        stack.removeEventListener('pointerup', onPointerUp);
        stack.removeEventListener('pointercancel', onPointerCancel);
        stack.removeEventListener('keydown', onKeyDown);
        delete stack._riparrSort;
    };
}

export function dispose(stack) {
    stack?._riparrSort?.();
}
