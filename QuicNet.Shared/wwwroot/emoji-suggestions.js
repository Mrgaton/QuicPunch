/* Sugerencias al escribir «:» y parte de un nombre en el mensaje, como «:smile» o «:corazon».
   Usa los datos y el orden de búsqueda de emoji-picker.js. */
(() => {
  const $ = id => document.getElementById(id);
  const limit = 24;
  let found = [], active = 0, range = null, dismissed = false;

  /** The text that is being written after the colon, or null. */
  function pending(input) {
    if (input.selectionStart !== input.selectionEnd) return null;
    const cursor = input.selectionStart ?? input.value.length;
    // Two characters at least, as in Discord, so that «:D», «:)» and the time 10:30 stay as they are.
    const match = input.value.slice(0, cursor).match(/(?:^|\s):([\p{L}\p{N}+][\p{L}\p{N}_+-]+)(:?)$/u);
    return match && {start:cursor - match[1].length - match[2].length - 1, end:cursor, text:match[1], closed:!!match[2]};
  }
  function hide() {
    found = []; range = null;
    $('chatEmojiSuggestions').hidden = true;
    if ($('messageInput').getAttribute('aria-activedescendant')?.startsWith('chatEmojiOption')) $('messageInput').removeAttribute('aria-activedescendant');
  }
  function mark(index) {
    active = (index + found.length) % found.length;
    const list = $('chatEmojiList');
    [...list.children].forEach((row, position) => row.setAttribute('aria-selected', String(position === active)));
    $('messageInput').setAttribute('aria-activedescendant', 'chatEmojiOption' + active);
    // scrollIntoView would also move the conversation behind.
    const row = list.children[active];
    if (row.offsetTop < list.scrollTop) list.scrollTop = row.offsetTop;
    else if (row.offsetTop + row.offsetHeight > list.scrollTop + list.clientHeight) list.scrollTop = row.offsetTop + row.offsetHeight - list.clientHeight;
  }
  function choose(index) {
    const item = found[index], input = $('messageInput'), {start, end} = range;
    hide();
    EmojiPicker.used(item);
    input.setRangeText(EmojiPicker.toned(item) + ' ', start, end, 'end');
    input.dispatchEvent(new Event('input', {bubbles:true}));
    input.focus({preventScroll:true});
  }
  async function suggest() {
    const input = $('messageInput'), wanted = dismissed ? null : pending(input);
    if (!wanted) { hide(); return; }
    if (!EmojiPicker.ready) {
      try { await EmojiPicker.load(); } catch { return; /* The text is sent as written. */ }
      if (document.activeElement === input) void suggest();
      return;
    }
    range = wanted;
    if (wanted.closed) {
      // The whole name between colons is already a choice.
      const exact = EmojiPicker.byCode(wanted.text);
      if (exact) { found = [exact]; choose(0); } else hide();
      return;
    }
    found = EmojiPicker.search(wanted.text, limit);
    if (!found.length) { hide(); return; }
    $('chatEmojiTitle').textContent = `Emojis que coinciden con :${wanted.text}`;
    $('chatEmojiList').replaceChildren(...found.map((item, index) => {
      const row = QP.el('button', 'chat-emoji-option'), code = EmojiPicker.code(item);
      row.type = 'button'; row.tabIndex = -1; row.id = 'chatEmojiOption' + index; row.title = item[1];
      row.setAttribute('role', 'option');
      row.append(QP.el('span', 'chat-emoji-glyph', EmojiPicker.toned(item)), QP.el('span', 'chat-emoji-code', `:${code}:`));
      row.addEventListener('pointerdown', event => event.preventDefault()); // The message keeps the keyboard.
      row.addEventListener('click', () => choose(index));
      row.addEventListener('pointermove', () => { if (active !== index) mark(index); });
      return row;
    }));
    $('chatEmojiSuggestions').hidden = false;
    $('chatEmojiList').scrollTop = 0;
    mark(0);
  }

  document.addEventListener('DOMContentLoaded', () => {
    const input = $('messageInput');
    input.addEventListener('input', () => { dismissed = false; void suggest(); });
    input.addEventListener('click', () => void suggest());
    input.addEventListener('blur', hide);
    input.addEventListener('keydown', event => {
      if (!found.length || event.isComposing || event.ctrlKey || event.altKey || event.metaKey) return;
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') mark(active + (event.key === 'ArrowDown' ? 1 : -1));
      else if ((event.key === 'Enter' || event.key === 'Tab') && !event.shiftKey) choose(active);
      else if (event.key === 'Escape') { dismissed = true; hide(); }
      else return;
      event.preventDefault(); event.stopImmediatePropagation();
    }, true);
    input.addEventListener('keyup', event => { if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) void suggest(); });
  });
})();
