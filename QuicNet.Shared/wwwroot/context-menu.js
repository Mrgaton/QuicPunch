/* Menús emergentes propios: clic derecho, pulsación larga, teclado y botones con opciones.
   Este archivo solo sabe dibujar y colocar menús y actuar sobre texto, enlaces y campos;
   las acciones de cada pantalla se registran en context-actions.js. */
(() => {
  const providers = [];
  const touchScreen = matchMedia('(pointer: coarse)');
  const topLayer = typeof HTMLElement.prototype.showPopover === 'function';
  const textField = 'textarea, [contenteditable="true"], input:not([type]), input:is([type=text],[type=search],[type=url],[type=email],[type=tel],[type=number],[type=password])';
  let current = null;

  function node(tag, className, text) {
    const element = document.createElement(tag);
    if (className) element.className = className;
    if (text !== undefined) element.textContent = text;
    return element;
  }
  function icon(id) {
    const ns = 'http://www.w3.org/2000/svg';
    const svg = document.createElementNS(ns, 'svg'), use = document.createElementNS(ns, 'use');
    svg.setAttribute('class', 'icon ui-icon');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    use.setAttribute('href', '#' + id);
    svg.append(use);
    return svg;
  }
  // Separators only make sense between actions: '-' at either end or repeated is dropped.
  function tidy(items) {
    const result = [];
    for (const item of (items || []).flat()) {
      if (!item || (item === '-' && (!result.length || result.at(-1) === '-'))) continue;
      result.push(item);
    }
    while (result.at(-1) === '-') result.pop();
    return result;
  }

  const enabledItems = panel => [...panel.querySelectorAll('[role^=menuitem]')].filter(item => !item.disabled);
  function focusItem(panel, item) { (item || panel).focus({preventScroll:true}); item?.scrollIntoView({block:'nearest'}); }

  async function run(item, button) {
    const menu = current;
    if (!item.keepOpen) close({restoreFocus: item.restoreFocus !== false});
    else button.disabled = true;
    try {
      const done = await item.action?.(button);
      if (item.keepOpen && current === menu && done !== false) close();
    } catch (error) {
      if (window.QP?.reportError) QP.reportError(error, 'Menú: ' + (item.label || item.title || ''));
      else console.error(error);
    } finally {
      if (item.keepOpen && button.isConnected) { button.disabled = false; button.focus({preventScroll:true}); }
    }
  }

  function buildItem(item, panel) {
    if (item === '-') {
      const line = node('hr'); line.setAttribute('role', 'separator');
      return line;
    }
    if (item.heading) {
      const heading = node('div', 'context-menu-heading');
      heading.append(node('strong', '', item.heading));
      if (item.detail) heading.append(node('span', '', item.detail));
      return heading;
    }
    // A row of small choices, such as quick reactions.
    if (item.row) {
      const row = node('div', 'context-menu-row' + (item.className ? ' ' + item.className : ''));
      row.setAttribute('role', 'group');
      if (item.title) row.setAttribute('aria-label', item.title);
      for (const choice of item.row) {
        const button = node('button', 'context-menu-choice', choice.label);
        button.type = 'button';
        button.setAttribute('role', choice.checked === undefined ? 'menuitem' : 'menuitemcheckbox');
        if (choice.checked !== undefined) button.setAttribute('aria-checked', String(!!choice.checked));
        button.setAttribute('aria-label', choice.title || choice.label);
        button.title = choice.title || '';
        if (choice.icon) button.replaceChildren(icon(choice.icon));
        button.disabled = !!choice.disabled;
        button.tabIndex = -1;
        button.addEventListener('click', () => run(choice, button));
        row.append(button);
      }
      return row;
    }
    const button = node('button', 'context-menu-item' + (item.danger ? ' danger' : ''));
    button.type = 'button';
    button.tabIndex = -1;
    button.disabled = !!item.disabled;
    const checkable = item.checked !== undefined;
    button.setAttribute('role', checkable ? item.radio ? 'menuitemradio' : 'menuitemcheckbox' : 'menuitem');
    if (checkable) button.setAttribute('aria-checked', String(!!item.checked));
    const mark = node('span', 'context-menu-icon');
    if (checkable) { if (item.checked) mark.append(icon('ui-icon-check')); }
    else if (item.icon) mark.append(icon(item.icon));
    if (item.tone) mark.dataset.tone = item.tone;
    const copy = node('span', 'context-menu-label', item.label);
    if (item.detail) copy.append(node('small', '', item.detail));
    button.append(mark, copy);
    if (item.hint) { const hint = node('kbd', 'context-menu-hint', item.hint); hint.setAttribute('aria-hidden', 'true'); button.append(hint); }
    if (item.title) button.title = item.title;
    if (item.items) {
      button.append(icon('ui-icon-chevron'));
      button.classList.add('has-submenu');
      button.setAttribute('aria-haspopup', 'menu');
      button.setAttribute('aria-expanded', 'false');
      button.addEventListener('click', () => openSubmenu(panel, button, item));
    } else button.addEventListener('click', () => run(item, button));
    return button;
  }

  function buildPanel(items, label) {
    const panel = node('div', 'context-menu-panel');
    panel.setAttribute('role', 'menu');
    panel.setAttribute('aria-orientation', 'vertical');
    if (label) panel.setAttribute('aria-label', label);
    panel.tabIndex = -1;
    panel.append(...tidy(items).map(item => buildItem(item, panel)));
    if (!panel.querySelector('.context-menu-icon > *')) panel.classList.add('no-icons');
    let hoverTimer;
    panel.addEventListener('pointerover', event => {
      if (event.pointerType !== 'mouse' || current?.sheet) return;
      const item = event.target.closest('[role^=menuitem]');
      if (!item || item.disabled || item === document.activeElement) return;
      focusItem(panel, item);
      clearTimeout(hoverTimer);
      hoverTimer = setTimeout(() => {
        if (!panel.isConnected || document.activeElement !== item) return;
        if (item.classList.contains('has-submenu')) { if (item.getAttribute('aria-expanded') !== 'true') { item.click(); focusItem(panel, item); } }
        else closeSubmenu(panel);
      }, 140);
    });
    return panel;
  }

  function closeSubmenu(panel) {
    const child = panel.submenu;
    if (!child) return;
    closeSubmenu(child);
    child.remove();
    child.opener?.setAttribute('aria-expanded', 'false');
    panel.submenu = null;
  }
  function openSubmenu(panel, button, item) {
    const wasOpen = button.getAttribute('aria-expanded') === 'true';
    closeSubmenu(panel);
    if (wasOpen && !current.sheet) return;
    const items = typeof item.items === 'function' ? item.items() : item.items;
    if (current.sheet) {
      // On a phone the second level takes the place of the first one, with a way back.
      const child = buildPanel([{label:item.label, icon:'ui-icon-back', keepOpen:true, action:() => { child.replaceWith(panel); focusItem(panel, button); return false; }}, '-', items], item.label);
      child.firstElementChild.classList.add('context-menu-back');
      panel.replaceWith(child);
      focusItem(child, enabledItems(child)[0]);
      return;
    }
    const child = buildPanel(items, item.label);
    child.opener = button; child.parentPanel = panel; panel.submenu = child;
    button.setAttribute('aria-expanded', 'true');
    current.root.append(child);
    const anchor = button.getBoundingClientRect(), width = child.offsetWidth, height = child.offsetHeight;
    const right = anchor.right + 4;
    place(child, right + width <= innerWidth - 8 ? right : Math.max(8, anchor.left - width - 4), Math.max(8, Math.min(anchor.top - 6, innerHeight - height - 8)));
    focusItem(child, enabledItems(child)[0]);
  }
  function place(panel, left, top) { panel.style.left = `${Math.round(left)}px`; panel.style.top = `${Math.round(top)}px`; }

  function position(panel, {x, y, anchor, align = 'start', side = 'bottom'}) {
    const width = panel.offsetWidth, height = panel.offsetHeight, margin = 8;
    let left = x, top = y;
    if (anchor) {
      const box = anchor.getBoundingClientRect();
      left = align === 'end' ? box.right - width : box.left;
      const above = box.top - height - 6, below = box.bottom + 6;
      const fitsAbove = above >= margin, fitsBelow = below + height <= innerHeight - margin;
      top = side === 'top' ? fitsAbove || !fitsBelow ? above : below : fitsBelow || !fitsAbove ? below : above;
    } else {
      if (left + width > innerWidth - margin) left = x - width;
      if (top + height > innerHeight - margin) top = Math.max(margin, innerHeight - height - margin);
    }
    place(panel, Math.max(margin, Math.min(left, innerWidth - width - margin)), Math.max(margin, Math.min(top, innerHeight - height - margin)));
  }

  function open({items, x = 0, y = 0, anchor, align, side, label = 'Opciones', source, className = '', onClose} = {}) {
    const list = tidy(items);
    close({restoreFocus:false});
    if (!list.length) return null;
    const origin = source || anchor;
    // Everything outside an open modal dialog or a full-screen element is inert or hidden.
    const fullscreen = document.fullscreenElement;
    const host = origin?.closest?.('dialog[open]') || (fullscreen?.contains(origin) ? fullscreen : document.body);
    const root = node('div', 'context-menu' + (className ? ' ' + className : ''));
    const sheet = touchScreen.matches && innerWidth <= 680;
    root.classList.toggle('is-sheet', sheet);
    if (topLayer) root.popover = 'manual';
    const panel = buildPanel(list, label);
    root.append(panel);
    host.append(root);
    if (topLayer) root.showPopover();
    current = {root, sheet, onClose, anchor, focus: document.activeElement};
    if (sheet) root.addEventListener('click', event => { if (event.target === root) close(); });
    else position(panel, {x, y, anchor, align, side});
    anchor?.setAttribute('aria-expanded', 'true');
    root.addEventListener('keydown', onKeydown);
    root.addEventListener('contextmenu', event => { event.preventDefault(); event.stopPropagation(); });
    focusItem(panel, null);
    return current;
  }

  function close({restoreFocus = true} = {}) {
    const menu = current;
    if (!menu) return false;
    current = null;
    const inside = menu.root.contains(document.activeElement);
    menu.root.remove();
    menu.anchor?.setAttribute('aria-expanded', 'false');
    menu.onClose?.();
    if (restoreFocus && inside) (menu.anchor?.isConnected ? menu.anchor : menu.focus?.isConnected ? menu.focus : null)?.focus({preventScroll:true});
    return true;
  }

  function onKeydown(event) {
    const panel = document.activeElement?.closest('.context-menu-panel');
    if (!panel) return;
    const items = enabledItems(panel), index = items.indexOf(document.activeElement);
    const row = document.activeElement.closest('.context-menu-row');
    const step = delta => {
      if (!items.length) return;
      let next = index < 0 ? delta > 0 ? 0 : items.length - 1 : (index + delta + items.length) % items.length;
      // Up and down leave a row of choices instead of walking through it.
      if (row) while (items[next].closest('.context-menu-row') === row && items.some(item => item.closest('.context-menu-row') !== row)) next = (next + Math.sign(delta) + items.length) % items.length;
      focusItem(panel, items[next]);
    };
    const key = event.key;
    if (key === 'ArrowDown') step(1);
    else if (key === 'ArrowUp') step(-1);
    else if (key === 'Home') focusItem(panel, items[0]);
    else if (key === 'End') focusItem(panel, items.at(-1));
    else if (row && (key === 'ArrowRight' || key === 'ArrowLeft')) {
      const choices = enabledItems(row), at = choices.indexOf(document.activeElement);
      focusItem(panel, choices[(at + (key === 'ArrowRight' ? 1 : -1) + choices.length) % choices.length]);
    }
    else if (key === 'ArrowRight' && document.activeElement.classList.contains('has-submenu')) document.activeElement.click();
    else if (key === 'ArrowLeft' && panel.parentPanel) { const {opener, parentPanel} = panel; closeSubmenu(parentPanel); focusItem(parentPanel, opener); }
    else if (key === 'Escape') {
      if (panel.parentPanel) { const {opener, parentPanel} = panel; closeSubmenu(parentPanel); focusItem(parentPanel, opener); }
      else close();
    }
    else if (key === 'Tab') close();
    else if (key.length === 1 && key !== ' ' && !event.ctrlKey && !event.metaKey && !event.altKey) {
      const letter = key.toLocaleLowerCase('es');
      const ordered = [...items.slice(index + 1), ...items.slice(0, index + 1)];
      focusItem(panel, ordered.find(item => item.textContent.trim().toLocaleLowerCase('es').startsWith(letter)) || document.activeElement);
    }
    else return;
    event.preventDefault();
    event.stopPropagation();
  }

  // ---- Text, links and fields -------------------------------------------------------------
  async function copyText(text) {
    if (window.QP?.copy) return QP.copy(text);
    try { await navigator.clipboard.writeText(text); } catch { document.execCommand('copy'); }
  }
  function notify(message) { window.QP?.toast?.(message, 'info'); }

  function fieldItems(field) {
    const editable = !field.readOnly && !field.disabled;
    const input = 'value' in field;
    // Number fields have no selection range; they act on their whole value.
    const range = input ? [field.selectionStart, field.selectionEnd] : null;
    const selected = input ? range[0] === null ? '' : field.value.slice(...range) : String(getSelection());
    const secret = field.type === 'password';
    const back = () => { field.focus({preventScroll:true}); if (range && range[0] !== null) field.setSelectionRange(...range); };
    return [
      editable && {label:'Cortar', icon:'menu-icon-cut', hint:'Ctrl+X', disabled:!selected || secret, restoreFocus:false, action:() => { back(); document.execCommand('cut'); }},
      {label:'Copiar', icon:'ui-icon-copy', hint:'Ctrl+C', disabled:!selected || secret, restoreFocus:false, action:() => { back(); document.execCommand('copy'); }},
      editable && {label:'Pegar', icon:'menu-icon-paste', hint:'Ctrl+V', restoreFocus:false, action:async () => {
        back();
        let text;
        try { text = await navigator.clipboard.readText(); }
        catch { notify('Pulsa Ctrl + V para pegar aquí.'); return; }
        back();
        // insertText keeps the undo history and raises the same input event as typing.
        if (text && !document.execCommand('insertText', false, text) && input) {
          field.setRangeText(text, range[0] ?? 0, range[1] ?? field.value.length, 'end');
          field.dispatchEvent(new Event('input', {bubbles:true}));
        }
      }},
      {label:'Seleccionar todo', icon:'menu-icon-select', hint:'Ctrl+A', disabled:input && !field.value, restoreFocus:false, action:() => { field.focus({preventScroll:true}); input ? field.select() : getSelection().selectAllChildren(field); }},
      editable && input && field.value && {label:'Vaciar campo', icon:'menu-icon-erase', restoreFocus:false, action:() => { field.focus({preventScroll:true}); field.select(); if (!document.execCommand('delete')) { field.value = ''; field.dispatchEvent(new Event('input', {bubbles:true})); } }}
    ];
  }
  function selectionItems(target) {
    const selection = getSelection(), text = String(selection).trim();
    if (!text || selection.isCollapsed || !selection.containsNode(target, true)) return null;
    return [{label:'Copiar selección', icon:'ui-icon-copy', hint:'Ctrl+C', action:() => copyText(text)}];
  }
  function linkItems(link) {
    const external = link.origin !== location.origin && /^https?:$/.test(link.protocol);
    if (!external) return null;
    return [
      {label:'Abrir enlace', icon:'menu-icon-open', detail:link.host, action:() => link.click()},
      {label:'Copiar enlace', icon:'menu-icon-link', action:() => copyText(link.href)}
    ];
  }
  /** Acciones a partir de los botones visibles de una tarjeta o cabecera: el menú y los botones nunca se contradicen.
      `labels` cambia o descarta (null) entradas por id o por texto. */
  function fromControls(container, selector = 'button, a.btn', labels = {}) {
    if (!container) return [];
    return [...container.querySelectorAll(selector)].map(control => {
      const visible = control.checkVisibility?.({visibilityProperty:true}) ?? control.offsetParent !== null;
      if (!visible || control.closest('[inert]')) return null;
      const text = (control.getAttribute('aria-label') && !control.textContent.trim() ? control.getAttribute('aria-label') : control.textContent).replace(/\s+/g, ' ').trim() || control.title;
      const label = control.id in labels ? labels[control.id] : text in labels ? labels[text] : text;
      if (!label) return null;
      const pressed = control.getAttribute('aria-pressed');
      return {label, icon:control.querySelector('use')?.getAttribute('href')?.slice(1), checked:pressed === null ? undefined : pressed === 'true',
        danger:control.matches('.danger, .discard'), disabled:control.disabled, title:control.disabled ? control.title : '', restoreFocus:false, action:() => control.click()};
    }).filter(Boolean);
  }
  // The innermost element with something to offer decides; an outer one is used only when it declines.
  function registeredItems(target, context) {
    const found = [];
    for (const provider of providers) {
      const element = target.closest(provider.selector);
      if (!element) continue;
      let depth = 0;
      for (let parent = element; parent; parent = parent.parentElement) depth++;
      found.push({provider, element, depth});
    }
    found.sort((a, b) => b.depth - a.depth);
    for (const {provider, element} of found) {
      const offered = provider.items(element, context);
      if (offered === true) return {items:[], handled:true}; // It opened something of its own.
      const items = tidy(offered);
      if (items.length) return {items, label:provider.label};
    }
    return {items:[]};
  }

  function itemsFor(target, context = {}) {
    const field = target.closest(textField);
    const extra = registeredItems(target, {...context, field});
    if (field) return {items:[...fieldItems(field), '-', ...(target.closest('[data-menu-field]') ? extra.items : [])], label:'Editar texto'};
    const link = target.closest('a[href]');
    if (extra.handled) return {items:[], handled:true};
    return {items:[selectionItems(target), '-', link && linkItems(link), '-', ...extra.items], label:extra.label};
  }

  document.addEventListener('contextmenu', event => {
    const byKeyboard = event.button !== 2 && event.pointerType !== 'touch';
    // Shift + right click still reaches the browser menu, for diagnosing the interface.
    if (event.defaultPrevented || (event.shiftKey && !byKeyboard)) return;
    let target = event.target instanceof Element ? event.target : event.target?.parentElement;
    if (!target) return;
    // Phones already have good native handles for editing text in a field.
    if (event.pointerType === 'touch' && target.closest(textField)) return;
    event.preventDefault();
    if (byKeyboard && document.activeElement && document.activeElement !== document.body) target = document.activeElement;
    const {items, label} = itemsFor(target, {event});
    let {clientX:x, clientY:y} = event;
    if (byKeyboard) { const box = target.getBoundingClientRect(); x = box.left + Math.min(24, box.width / 2); y = box.top + Math.min(24, box.height); }
    if (event.pointerType === 'touch') getSelection()?.removeAllRanges();
    open({items, x, y, label, source:target});
  });

  document.addEventListener('pointerdown', event => {
    if (current && !current.root.contains(event.target) && !current.anchor?.contains(event.target)) close({restoreFocus:false});
  }, true);
  document.addEventListener('wheel', event => { if (current && !current.root.contains(event.target)) close({restoreFocus:false}); }, {capture:true, passive:true});
  window.addEventListener('blur', () => close({restoreFocus:false}));
  window.addEventListener('resize', () => close({restoreFocus:false}));
  window.addEventListener('popstate', () => close({restoreFocus:false}));

  window.QuicMenu = {
    open, close, icon, copyText, fromControls,
    get isOpen() { return !!current; },
    register(selector, items, label) { providers.push({selector, items, label}); },
    /** Un botón que abre y cierra su propio menú. `options` se calcula al abrir. */
    attach(button, options) {
      button.setAttribute('aria-haspopup', 'menu');
      button.setAttribute('aria-expanded', 'false');
      button.addEventListener('click', () => {
        if (current?.anchor === button) { close(); return; }
        const menu = open({anchor:button, ...options()});
        // Opened from the keyboard, the first action is ready to use.
        if (menu && button.matches(':focus-visible')) { const panel = menu.root.firstElementChild; focusItem(panel, enabledItems(panel)[0]); }
      });
    }
  };
})();
