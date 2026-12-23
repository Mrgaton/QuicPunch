/* Selector de emojis de los mensajes: categorías, recientes, búsqueda en español e inglés y tono de piel.
   Los datos (vendor/emoji/es.json) se cargan la primera vez que se abre. */
globalThis.EmojiPicker = (() => {
  const $ = id => document.getElementById(id);
  const tabs = {Recientes:'🕘', 'Caras y emociones':'😀', 'Personas y gestos':'👋', 'Animales y naturaleza':'🐻', 'Comida y bebida':'🍔',
    'Viajes y lugares':'🚗', 'Actividades':'⚽', 'Objetos':'💡', 'Símbolos':'❤️', 'Banderas':'🏁'};
  const tones = [['✋','Tono predeterminado'],['✋🏻','Tono claro'],['✋🏼','Tono claro medio'],['✋🏽','Tono medio'],['✋🏾','Tono oscuro medio'],['✋🏿','Tono oscuro']];
  const starters = ['👍','❤️','😂','🎉','🙏','😊','🔥','👏'];
  const recentKey = 'qp_recent_emojis', toneKey = 'qp_emoji_tone';
  let groups = null, loading = null, byEmoji = null, observer = null;
  const normalize = value => value.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().trim();
  const stored = (key, fallback) => { try { return JSON.parse(localStorage.getItem(key)) ?? fallback; } catch { return fallback; } };
  const store = (key, value) => { try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* Private storage may be full or disabled. */ } };
  let tone = Math.max(0, Math.min(5, Number(stored(toneKey, 0)) || 0));

  function toned([emoji, , , accepts]) {
    if (!accepts || !tone) return emoji;
    const [first, ...rest] = [...emoji];
    if (rest[0] === '\uFE0F') rest.shift();
    return first + String.fromCodePoint(0x1F3FA + tone) + rest.join('');
  }
  function load() {
    return loading ??= fetch('/vendor/emoji/es.json').then(response => {
      if (!response.ok) throw new Error('No se pudieron cargar los emojis.');
      return response.json();
    }).then(data => {
      groups = data;
      byEmoji = new Map(groups.flatMap(group => group.items.map(item => [item[0], item])));
    }).catch(error => { loading = null; throw error; });
  }
  function button(item) {
    const node = QP.el('button', 'emoji-item', toned(item));
    node.type = 'button'; node.title = item[1]; node.dataset.emoji = item[0];
    node.setAttribute('aria-label', item[1]);
    return node;
  }
  function section(name, items) {
    const block = QP.el('section', 'emoji-section'), grid = QP.el('div');
    block.dataset.group = name; block.setAttribute('aria-label', name);
    // The browser skips layout of far sections; tell it their real height so the tabs jump to the right place.
    grid.style.containIntrinsicBlockSize = `auto ${Math.ceil(items.length / 8) * 40}px`;
    grid.append(...items.map(button));
    block.append(QP.el('h3', '', name), grid);
    return block;
  }
  function recents() {
    const saved = stored(recentKey, []);
    return [...new Set([...(Array.isArray(saved) ? saved : []), ...starters])].map(emoji => byEmoji.get(emoji)).filter(Boolean).slice(0, 24);
  }
  function describe(item) {
    $('emojiPreview').textContent = item ? toned(item) : '👋';
    $('emojiName').textContent = item ? item[1][0].toLocaleUpperCase('es') + item[1].slice(1) : 'Elige un emoji';
  }

  function render() {
    const grid = $('emojiGrid'), search = normalize($('emojiSearch').value);
    observer?.disconnect();
    $('emojiTabs').hidden = !!search;
    $('emojiTone').textContent = tones[tone][0];
    describe(null);
    if (!groups) return;
    if (search) {
      const terms = search.split(/\s+/);
      const scored = groups.flatMap(group => group.items).map(item => {
        const name = normalize(item[1]), text = `${item[0]} ${name} ${normalize(item[2])}`;
        if (!terms.every(term => text.includes(term))) return null;
        return {item, score:name === search ? 0 : name.startsWith(search) ? 1 : name.split(' ').some(word => word.startsWith(terms[0])) ? 2 : text.split(' ').includes(terms[0]) ? 3 : 4};
      }).filter(Boolean).sort((a, b) => a.score - b.score).slice(0, 160);
      if (scored.length) grid.replaceChildren(section('Resultados', scored.map(entry => entry.item)));
      else { const empty = QP.el('p', 'emoji-empty', 'No se encontraron emojis.'); empty.setAttribute('role', 'status'); grid.replaceChildren(empty); }
      grid.scrollTop = 0;
      return;
    }
    const sections = [section('Recientes', recents()), ...groups.map(group => section(group.name, group.items))];
    grid.replaceChildren(...sections);
    grid.scrollTop = 0;
    $('emojiTabs').replaceChildren(...sections.map(block => {
      const tab = QP.el('button', '', tabs[block.dataset.group]);
      tab.type = 'button'; tab.title = block.dataset.group; tab.dataset.group = block.dataset.group; tab.setAttribute('aria-label', block.dataset.group);
      tab.addEventListener('click', () => { grid.scrollTop = block.offsetTop - grid.offsetTop; mark(block.dataset.group); });
      return tab;
    }));
    mark('Recientes');
    observer = new IntersectionObserver(entries => {
      for (const entry of entries) if (entry.isIntersecting) mark(entry.target.dataset.group);
    }, {root:grid, rootMargin:'0px 0px -85% 0px'});
    sections.forEach(block => observer.observe(block));
  }
  function mark(name) { for (const tab of $('emojiTabs').children) tab.setAttribute('aria-current', String(tab.dataset.group === name)); }

  const isOpen = () => !!$('emojiPopover') && !$('emojiPopover').classList.contains('hidden');
  function position() {
    const popover = $('emojiPopover'), anchor = $('emojiBtn').getBoundingClientRect();
    popover.style.setProperty('--emoji-room', `${Math.max(160, anchor.top - 20)}px`);
    popover.style.left = `${Math.max(8, Math.min(anchor.right - popover.offsetWidth + 8, innerWidth - popover.offsetWidth - 8))}px`;
    popover.style.top = `${Math.max(8, anchor.top - popover.offsetHeight - 12)}px`;
  }
  async function open() {
    const popover = $('emojiPopover');
    $('emojiSearch').value = '';
    popover.classList.remove('hidden');
    $('emojiBtn').setAttribute('aria-expanded', 'true');
    render(); position();
    // A phone keyboard would hide the picker that was just opened.
    if (!matchMedia('(pointer: coarse)').matches) $('emojiSearch').focus({preventScroll:true});
    if (groups) return;
    $('emojiGrid').replaceChildren(QP.el('p', 'emoji-empty', 'Cargando emojis…'));
    try { await load(); if (isOpen()) render(); }
    catch (error) { $('emojiGrid').replaceChildren(QP.el('p', 'emoji-empty', error.message)); }
  }
  function close(restoreFocus = false) {
    if (!$('emojiPopover') || !isOpen()) return;
    $('emojiPopover').classList.add('hidden');
    observer?.disconnect();
    $('emojiBtn').setAttribute('aria-expanded', 'false');
    if (restoreFocus) $('emojiBtn').focus({preventScroll:true});
  }
  function insert(emoji) {
    const input = $('messageInput');
    input.setRangeText(emoji, input.selectionStart ?? input.value.length, input.selectionEnd ?? input.value.length, 'end');
    input.dispatchEvent(new Event('input', {bubbles:true}));
  }
  function choose(item, keepOpen) {
    store(recentKey, [item[0], ...stored(recentKey, []).filter(emoji => emoji !== item[0])].slice(0, 24));
    insert(toned(item));
    if (keepOpen) return;
    close();
    $('messageInput').focus();
  }

  document.addEventListener('DOMContentLoaded', () => {
    const grid = $('emojiGrid');
    $('emojiBtn').addEventListener('click', () => isOpen() ? close() : void open());
    $('emojiSearch').addEventListener('input', render);
    grid.addEventListener('click', event => {
      const item = byEmoji?.get(event.target.closest('.emoji-item')?.dataset.emoji);
      // Shift adds several in a row, as in other chats.
      if (item) choose(item, event.shiftKey);
    });
    for (const type of ['pointerover', 'focusin']) grid.addEventListener(type, event => {
      const item = byEmoji?.get(event.target.closest?.('.emoji-item')?.dataset.emoji);
      if (item) describe(item);
    });
    $('emojiPopover').addEventListener('keydown', event => {
      const items = [...grid.querySelectorAll('.emoji-item')], index = items.indexOf(document.activeElement);
      if (event.key === 'Enter' && event.target === $('emojiSearch')) { event.preventDefault(); if ($('emojiSearch').value.trim()) items[0]?.click(); return; }
      if (event.key === 'ArrowDown' && event.target === $('emojiSearch')) { event.preventDefault(); items[0]?.focus(); return; }
      if (index < 0 || !event.key.startsWith('Arrow')) return;
      event.preventDefault();
      if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') { items[index + (event.key === 'ArrowRight' ? 1 : -1)]?.focus(); return; }
      const box = items[index].getBoundingClientRect(), down = event.key === 'ArrowDown';
      const ahead = down ? items.slice(index + 1) : items.slice(0, index).reverse();
      const next = ahead.find(item => { const other = item.getBoundingClientRect(); return (down ? other.top > box.top + 5 : other.top < box.top - 5) && Math.abs(other.left - box.left) < 5; });
      if (next) next.focus(); else if (!down) $('emojiSearch').focus();
    });
    QuicMenu.attach($('emojiTone'), () => ({align:'end', side:'top', source:$('emojiPopover'), label:'Tono de piel', items:[{title:'Tono de piel', row:tones.map(([hand, name], index) => ({
      label:hand, title:name, checked:index === tone, action:() => { tone = index; store(toneKey, tone); render(); }}))}]}));
    const outside = event => {
      if (isOpen() && !$('emojiPopover').contains(event.target) && !$('emojiBtn').contains(event.target) && !event.target.closest?.('.context-menu')) close();
    };
    document.addEventListener('pointerdown', outside, true);
    document.addEventListener('focusin', outside);
    window.addEventListener('blur', () => close());
    window.addEventListener('resize', () => close());
    document.addEventListener('visibilitychange', () => { if (document.hidden) close(); });
  });
  return {open, close, insert, isOpen};
})();
