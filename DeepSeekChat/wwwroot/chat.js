/**
 * Чат-логика: отправка запроса к своему бэкенду, отображение сообщений,
 * список чатов в левой панели, SQLite-персистентность через REST.
 * Поддерживает стриминг (SSE) — токены появляются постепенно.
 */
(function() {
  'use strict';

  var textarea = document.getElementById('chatTextarea');
  var sendBtn = document.getElementById('chatSendBtn');
  var chatBody = document.getElementById('chatBody');
  var modelDropdown = document.getElementById('modelDropdown');
  var modeDropdown = document.getElementById('modeDropdown');
  var chatsList = document.getElementById('chatsList');
  var newChatBtn = document.getElementById('newChatBtn');
  var workdirInput = document.getElementById('workdirInput');
  var pasteWorkdirBtn = document.getElementById('pasteWorkdirBtn');
  var projectHeader = document.getElementById('projectHeader');
  var projectName = document.getElementById('projectName');
  var projectClearBtn = document.getElementById('projectClearBtn');
  var thinkingCheck = document.getElementById('thinkingCheck');
  var radioMax = document.getElementById('radioMax');
  var chatInputZone = document.getElementById('chatInputZone');
  var chatThinkingBar = document.getElementById('chatThinkingBar');
  var chatAttachmentsEl = document.getElementById('chatAttachments');
  var contextListEl = document.getElementById('contextList');
  var contextOpenBtn = document.getElementById('contextOpenBtn');
  var sizeIndicator = document.getElementById('sizeIndicator');

  if (!textarea || !sendBtn || !chatBody) return;

  // ===== Состояние =====
  var currentChatId = null;        // id активного чата (null = пока не создан)
  var lastMessageDate = null;      // дата последнего отрендеренного сообщения (для плашек)
  var emptyShown = true;           // показана ли заставка "DeepSeek Dev Chat"
  var chatsCache = [];             // кеш списка чатов (отсортирован по updated_at DESC)
  var SCROLL_STORAGE_KEY = 'dschat:scrollPositions';
  var scrollPositions = loadScrollPositions(); // { chatId: scrollTop }, переживает перезагрузку

  function loadScrollPositions() {
    try {
      var raw = localStorage.getItem(SCROLL_STORAGE_KEY);
      if (!raw) return {};
      var parsed = JSON.parse(raw);
      return (parsed && typeof parsed === 'object') ? parsed : {};
    } catch (e) {
      return {};
    }
  }

  function persistScrollPositions() {
    try {
      localStorage.setItem(SCROLL_STORAGE_KEY, JSON.stringify(scrollPositions));
    } catch (e) {
      // quota / приватный режим — игнорируем
    }
  }

  function saveCurrentScroll() {
    if (currentChatId != null && !emptyShown) {
      scrollPositions[currentChatId] = chatBody.scrollTop;
      persistScrollPositions();
    }
  }

  // ===== Авто-скролл =====
  // Поведение: пока пользователь у самого низа чата, новые токены и плашки
  // двигают view вместе с собой; если пользователь отскроллил наверх читать
  // более ранний контент — программный скролл прекращается до момента, пока
  // он сам не вернётся к низу. Один scroll-event на chatBody обслуживает
  // оба типа скролла (пользовательский и программный): логика "near bottom"
  // одна и та же, флаг обновляется корректно.
  var AUTO_SCROLL_THRESHOLD = 40; // px — насколько близко к низу считать "у дна"
  var autoScrollEnabled = true;

  function isNearBottom() {
    if (!chatBody) return true;
    return chatBody.scrollHeight - chatBody.scrollTop - chatBody.clientHeight <= AUTO_SCROLL_THRESHOLD;
  }

  // Условный скролл: используется при стрим-чанках, плашках инструментов,
  // финализации сегмента — то есть для событий, которые сами по себе не
  // должны вырывать пользователя из чтения.
  function maybeAutoScroll() {
    if (!chatBody || !autoScrollEnabled) return;
    chatBody.scrollTop = chatBody.scrollHeight;
  }

  // Безусловный скролл: для отправки нового сообщения и для появления
  // полоски «модель отвечает» (укорачивает chatBody). Заодно включаем
  // авто-скролл обратно — пользователь сам инициировал быть у низа.
  function forceScrollToBottom() {
    if (!chatBody) return;
    chatBody.scrollTop = chatBody.scrollHeight;
    autoScrollEnabled = true;
  }

  if (chatBody) {
    chatBody.addEventListener('scroll', function() {
      autoScrollEnabled = isNearBottom();
    }, { passive: true });
  }

  // ===== Рабочая директория (своя у каждого чата) =====
  // workingDir отражает рабочую директорию ТЕКУЩЕГО чата. Источник правды — БД
  // (колонка working_dir в chats). На клиенте это зеркало активного чата.
  var workingDir = null;

  // Состояние поля пути: 'valid' (зелёный), 'invalid' (красный),
  // 'checking' (жёлтый, идёт проверка) или null (нейтральный).
  function setWorkdirState(state) {
    if (!workdirInput) return;
    workdirInput.classList.remove('workdir-valid', 'workdir-invalid', 'workdir-checking');
    if (state === 'valid') workdirInput.classList.add('workdir-valid');
    else if (state === 'invalid') workdirInput.classList.add('workdir-invalid');
    else if (state === 'checking') workdirInput.classList.add('workdir-checking');
  }

  // Последняя секция пути: "E:\Прог\Bootstrap" -> "Bootstrap"
  function pathBasename(p) {
    if (!p) return '';
    var parts = p.split(/[\\/]+/).filter(function(s) { return s.length > 0; });
    return parts.length ? parts[parts.length - 1] : p;
  }

  // Блок "Проект" всегда виден (чтобы список чатов не прыгал) — меняется
  // только название. valid: true | false | null(проверяется/нет данных).
  function renderProjectName(valid) {
    if (!projectName) return;
    if (workingDir) {
      projectName.textContent = pathBasename(workingDir);
      projectName.title = (valid === false ? 'Папка не найдена: ' : '') + workingDir;
      projectName.classList.toggle('project-name-missing', valid === false);
      if (projectClearBtn) projectClearBtn.style.display = '';
    } else {
      projectName.textContent = '';
      projectName.title = '';
      projectName.classList.remove('project-name-missing');
      if (projectClearBtn) projectClearBtn.style.display = 'none';
    }
  }

  // Убирает рабочую директорию у текущего чата (кнопка "−").
  async function clearWorkdir() {
    if (currentChatId != null) {
      try {
        await fetch('/api/chats/' + currentChatId + '/workdir', {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ path: '' })
        });
      } catch (e) {
        alert('Не удалось убрать директорию: ' + e.message);
        return;
      }
      await loadChatsList(); // обновляем кеш — у чата больше нет workingDir
    }
    setChatWorkdir(null); // очищаем поле и шапку
  }

  if (projectClearBtn) {
    projectClearBtn.addEventListener('click', clearWorkdir);
  }

  // Отражает рабочую директорию чата в поле/шапке (без записи в БД).
  function setChatWorkdir(path) {
    workingDir = path || null;
    workdirInput.value = workingDir || '';
    // Цвет поля выставится после живой проверки; пока — нейтральный/проверка.
    setWorkdirState(workingDir ? 'checking' : null);
    renderProjectName(null);
  }

  // Живая проверка существования папки при открытии чата. forChatId защищает
  // от гонки: если пока шёл запрос, пользователь переключил чат — игнорируем.
  async function revalidateWorkdir(path, forChatId) {
    if (!path) return;
    try {
      var resp = await fetch('/api/workdir/validate', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ path: path })
      });
      var data = await resp.json();
      if (currentChatId !== forChatId) return; // уже другой чат открыт
      setWorkdirState(data.valid ? 'valid' : 'invalid');
      renderProjectName(!!data.valid);
    } catch (e) {
      if (currentChatId !== forChatId) return;
      // Не удалось проверить (сеть/сервер) — оставляем нейтральным.
      setWorkdirState(null);
    }
  }

  // Возвращает id чата, к которому привязать директорию: текущий, либо
  // переиспользуем пустой, либо создаём новый.
  async function ensureChatId() {
    if (currentChatId != null) return currentChatId;
    for (var i = 0; i < chatsCache.length; i++) {
      if (chatsCache[i].messageCount === 0) {
        currentChatId = chatsCache[i].id;
        setActiveInList(currentChatId);
        return currentChatId;
      }
    }
    try {
      var resp = await fetch('/api/chats', { method: 'POST' });
      if (!resp.ok) return null;
      var chat = await resp.json();
      currentChatId = chat.id;
      await loadChatsList();
      showEmpty();
      return currentChatId;
    } catch (e) {
      return null;
    }
  }

  // Проверяет путь на сервере и, если валиден, сохраняет его в текущий чат.
  async function applyWorkdir(rawPath) {
    var path = (rawPath || '').trim().replace(/^"+|"+$/g, '').trim();
    if (!path) return false;

    // 1. Валидация (чат для этого не нужен).
    var data;
    try {
      var resp = await fetch('/api/workdir/validate', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ path: path })
      });
      data = await resp.json();
    } catch (e) {
      alert('Ошибка проверки пути: ' + e.message);
      return false;
    }

    if (!data.valid) {
      workdirInput.value = data.path || path;
      setWorkdirState('invalid');
      alert('Рабочая директория не задана: ' + (data.reason || 'папка не найдена'));
      return false;
    }

    // 2. Путь валиден — нужен чат, к которому его привязать.
    var id = await ensureChatId();
    if (id == null) {
      alert('Не удалось создать чат для проекта');
      return false;
    }

    // 3. Сохраняем директорию в чат.
    try {
      await fetch('/api/chats/' + id + '/workdir', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ path: data.path })
      });
    } catch (e) {
      alert('Не удалось сохранить директорию: ' + e.message);
      return false;
    }

    workingDir = data.path;
    workdirInput.value = data.path;
    setWorkdirState('valid');
    renderProjectName(true);
    await loadChatsList(); // чтобы чат в кеше нёс новую workingDir
    return true;
  }

  async function pasteWorkdirFromClipboard() {
    if (!navigator.clipboard || !navigator.clipboard.readText) {
      alert('Буфер обмена недоступен в этом браузере. Откройте приложение по http://localhost.');
      return;
    }
    try {
      var text = await navigator.clipboard.readText();
      if (!text || !text.trim()) {
        alert('Буфер обмена пуст.');
        return;
      }
      await applyWorkdir(text);
    } catch (e) {
      alert('Не удалось прочитать буфер обмена: ' + e.message);
    }
  }

  if (pasteWorkdirBtn) {
    pasteWorkdirBtn.addEventListener('click', pasteWorkdirFromClipboard);
  }

  // Кнопка-папка: выбор рабочей директории через нативный диалог Windows
  // (открывается на сервере — локальной машине). Дальше — тот же applyWorkdir.
  async function browseWorkdirFromDialog() {
    var btn = document.getElementById('browseWorkdirBtn');
    if (btn) btn.disabled = true; // диалог модальный — защищаемся от повторных кликов
    try {
      var resp = await fetch('/api/workdir/pick', { method: 'POST' });
      var data = await resp.json().catch(function() { return {}; });
      if (!resp.ok) {
        alert('Ошибка: ' + (data.error || 'не удалось открыть выбор папки'));
        return;
      }
      if (data.cancelled || !data.path) return; // нажали «Отмена»
      await applyWorkdir(data.path);
    } catch (e) {
      alert('Ошибка сети: ' + e.message);
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  var browseWorkdirBtn = document.getElementById('browseWorkdirBtn');
  if (browseWorkdirBtn) {
    browseWorkdirBtn.addEventListener('click', browseWorkdirFromDialog);
  }

  // ===== Индикатор размера запроса (кнопка "N%" в шапке) =====
  // Сервер с каждым раундом шлёт { size, limit, pct } — обновляем подпись и подсветку.
  var SIZE_INDICATOR_CLICK_HINT = '\n\nКлик — сжать историю чата (удалить tool-следы).';

  function updateSizeIndicator(info) {
    if (!sizeIndicator || !info) return;
    var pct = Math.max(0, info.pct || 0);
    sizeIndicator.textContent = pct + '%';
    sizeIndicator.title =
      'Размер запроса: ' + (info.size || 0).toLocaleString('ru-RU') +
      ' / ' + (info.limit || 0).toLocaleString('ru-RU') + ' символов (' + pct + '%)' +
      SIZE_INDICATOR_CLICK_HINT;
    sizeIndicator.classList.toggle('proc-btn-warn', pct >= 80 && pct < 100);
    sizeIndicator.classList.toggle('proc-btn-over', pct >= 100);
  }

  // Сброс индикатора (нет активного чата → нечего показывать).
  function resetSizeIndicator() {
    if (!sizeIndicator) return;
    sizeIndicator.textContent = '0%';
    sizeIndicator.title = 'Размер последнего запроса от лимита (символов)' + SIZE_INDICATOR_CLICK_HINT;
    sizeIndicator.classList.remove('proc-btn-warn', 'proc-btn-over');
  }

  // Сжатие истории текущего чата. Запускается кликом по индикатору «N%».
  // Сначала уточняем намерение модальным окном, потом дёргаем серверный compact.
  // После успеха перечитываем чат и пересчитываем размер запроса.
  async function compactCurrentChat() {
    if (currentChatId == null) return; // нечего сжимать
    if (isStreaming) {
      alert('Нельзя сжимать историю во время ответа модели. Дождись завершения или останови.');
      return;
    }
    var ctx = window.AppContext || {};
    var mode = (ctx.compactMode === 'full') ? 'full' : 'tail';
    var tailCount = parseInt(ctx.compactTailCount, 10) || 25;

    var modeLine = (mode === 'full')
      ? 'Режим: полная чистка — все следы инструментов будут удалены.'
      : 'Режим: оставить хвост последних ' + tailCount + ' вызовов — '
        + 'модель будет помнить только последние ' + tailCount + ' обращений.';

    var ok = await confirmAction({
      title: 'Сжать историю чата',
      message:
        'Из истории чата будут безвозвратно удалены результаты вызовов инструментов (сообщения role=tool) и записи tool_calls у ассистентских сообщений. ' +
        'Тексты твоих сообщений и ответов модели сохранятся. Размер запроса к модели уменьшится.\n\n' +
        modeLine + '\n\n' +
        'Изменить режим можно в Настройки → Контекст.',
      confirmText: 'Сжать',
      danger: true
    });
    if (!ok) return;

    var forChatId = currentChatId;
    try {
      var resp = await fetch('/api/chats/' + forChatId + '/compact', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ mode: mode, tailCount: tailCount })
      });
      var data = await resp.json().catch(function() { return {}; });
      if (!resp.ok) {
        alert('Ошибка сжатия: ' + (data.error || resp.status));
        return;
      }
      // Перечитываем чат (новый порядок сообщений) и пересчитываем размер.
      if (currentChatId === forChatId) {
        await openChat(forChatId);
      }
      // Короткая нотификация о результате — в title индикатора на пару секунд.
      var report = 'Сжато · удалено: ' + (data.deleted || 0)
                 + ', очищено tool_calls: ' + (data.cleared || 0);
      if (sizeIndicator) {
        var oldTitle = sizeIndicator.title;
        sizeIndicator.title = report + '\n\n' + oldTitle;
        setTimeout(function() { sizeIndicator.title = oldTitle; }, 4000);
      }
    } catch (e) {
      alert('Ошибка сети: ' + e.message);
    }
  }

  if (sizeIndicator) {
    sizeIndicator.addEventListener('click', compactCurrentChat);
  }

  // Запросить у сервера размер «следующего запроса» для текущей истории чата.
  // Используется при openChat (включая импортированные чаты).
  async function refreshSizeForCurrentChat() {
    if (currentChatId == null) { resetSizeIndicator(); return; }
    var forChatId = currentChatId;
    try {
      var resp = await fetch('/api/chats/' + forChatId + '/size');
      if (!resp.ok) return;
      var data = await resp.json();
      if (currentChatId !== forChatId) return; // пользователь успел переключить чат
      updateSizeIndicator(data);
    } catch (e) { /* тихо */ }
  }

  // ===== Заставка / очистка чата =====
  var EMPTY_HTML =
    '<div class="chat-empty">' +
      '<div class="empty-icon">🤖</div>' +
      '<div class="empty-title">DeepSeek Dev Chat</div>' +
      '<div class="empty-sub">' +
        '1. Укажи путь к проекту вверху<br>' +
        '2. Напиши задачу' +
      '</div>' +
    '</div>';

  function showEmpty() {
    chatBody.innerHTML = EMPTY_HTML;
    emptyShown = true;
    lastMessageDate = null;
  }

  function clearChat() {
    chatBody.innerHTML = '';
    emptyShown = false;
    lastMessageDate = null;
  }

  function removeEmptyIfNeeded() {
    if (emptyShown) {
      chatBody.innerHTML = '';
      emptyShown = false;
    }
  }

  // ===== Плашка с датой/временем =====
  function formatDateChip(d) {
    var dateStr = d.toLocaleDateString('ru-RU', { day: 'numeric', month: 'long', year: 'numeric' });
    var timeStr = d.toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' });
    return dateStr + ', ' + timeStr;
  }

  function isSameDay(a, b) {
    return a.getFullYear() === b.getFullYear()
      && a.getMonth() === b.getMonth()
      && a.getDate() === b.getDate();
  }

  function appendDateDivider(date) {
    var divider = document.createElement('div');
    divider.className = 'chat-date-divider';
    var pill = document.createElement('span');
    pill.className = 'chat-date-pill';
    pill.textContent = formatDateChip(date);
    divider.appendChild(pill);
    chatBody.appendChild(divider);
  }

  function maybeAddDateDivider(date) {
    if (lastMessageDate && isSameDay(lastMessageDate, date)) return;
    lastMessageDate = date;
    appendDateDivider(date);
  }

  // ===== Хелперы дропдаунов =====
  function getSelectedModel() {
    if (!modelDropdown) return 'deepseek-v4-flash';
    var active = modelDropdown.querySelector('.dropdown-item.active');
    return active ? active.getAttribute('data-model') : 'deepseek-v4-flash';
  }

  function getSelectedMode() {
    if (!modeDropdown) return 'chat';
    var active = modeDropdown.querySelector('.dropdown-item.active');
    return active ? active.getAttribute('data-mode') : 'chat';
  }

  // Состояние Thinking: включён ли + уровень усилий (high/max).
  function getThinking() {
    var on = !!(thinkingCheck && thinkingCheck.checked);
    var effort = (radioMax && radioMax.checked) ? 'max' : 'high';
    return { thinking: on, effort: effort };
  }

  // ===== Markdown =====
  // Рендерим Markdown только для сообщений ассистента. Пользовательские
  // оставляем plain text — что напечатал, то и видит, без сюрпризов разметки.
  function renderMarkdownInto(el, raw) {
    if (typeof marked === 'undefined' || typeof DOMPurify === 'undefined') {
      el.textContent = raw; // библиотеки не загрузились — безопасный фоллбэк
      return;
    }
    try {
      var html = marked.parse(raw, { gfm: true, breaks: true });
      el.innerHTML = DOMPurify.sanitize(html);
    } catch (e) {
      el.textContent = raw;
    }
  }

  // ===== Рендер сообщений =====
  // У пользователя — простой пузырь (как и было). У ассистента — «ход» (turn):
  // контейнер, внутри которого по мере прихода событий чередуются сегменты
  // текста и плашки инструментов. Это позволяет показывать порядок реальных
  // событий: текст₁ → инструмент A → текст₂ → инструмент B → текст₃.

  function addUserMessage(text, date) {
    removeEmptyIfNeeded();
    maybeAddDateDivider(date || new Date());
    var msg = document.createElement('div');
    msg.className = 'chat-message chat-message-user';
    msg.textContent = text;
    chatBody.appendChild(msg);
    forceScrollToBottom();
    return msg;
  }

  // Создаёт пустой ассистентский «ход» без сегментов. Сегменты будут
  // добавляться по мере поступления текста / вызовов инструментов.
  function createAssistantTurn(date) {
    removeEmptyIfNeeded();
    maybeAddDateDivider(date || new Date());
    var turn = document.createElement('div');
    turn.className = 'chat-turn chat-turn-assistant';
    chatBody.appendChild(turn);
    return turn;
  }

  // Возвращает (или создаёт) активный «стриминговый» сегмент в конце хода.
  // Это последний дочерний элемент типа .chat-turn-segment; если его нет
  // или он уже закрыт (без класса .streaming), создаём новый.
  function ensureStreamingSegment(turn) {
    var last = turn.lastElementChild;
    if (last && last.classList.contains('chat-turn-segment') && last.classList.contains('streaming')) {
      return last;
    }
    var seg = document.createElement('div');
    seg.className = 'chat-message chat-message-assistant markdown-body chat-turn-segment streaming';
    turn.appendChild(seg);
    return seg;
  }

  // Закрывает активный сегмент: либо рендерит в него Markdown (если есть текст),
  // либо удаляет, если сегмент пуст (например, инструменты были вызваны
  // подряд без текста между ними — пустой пузырь в этом случае не нужен).
  function finalizeStreamingSegment(turn) {
    var last = turn.lastElementChild;
    if (!last || !last.classList.contains('chat-turn-segment') || !last.classList.contains('streaming')) return;
    last.classList.remove('streaming');
    var text = last.textContent || '';
    if (text.length === 0) {
      last.remove();
    } else {
      renderMarkdownInto(last, text);
    }
  }

  // Добавляет chunk токенов в активный сегмент. Если сегмент только что создан
  // (пуст), срезаем ведущие переводы строк — сервер вставляет "\n\n" между
  // раундами, а у нас визуальный разрыв уже создан плашкой инструмента.
  function appendStreamChunk(turn, chunk) {
    if (!chunk) return;
    var seg = ensureStreamingSegment(turn);
    if (seg.textContent.length === 0) {
      chunk = chunk.replace(/^\s+/, '');
      if (!chunk) return;
    }
    seg.textContent += chunk;
  }

  // Совместимость со старым кодом (импорт чатов и т.п.): для роли user — пузырь,
  // для assistant — одиночный завершённый сегмент в собственном ходе.
  function addMessage(text, role, date) {
    if (role === 'user') return addUserMessage(text, date);
    var turn = createAssistantTurn(date);
    appendAssistantSegment(turn, text);
    maybeAutoScroll();
    return turn;
  }

  // Готовый (не стриминговый) текстовый сегмент: для рендера истории чата.
  function appendAssistantSegment(turn, text) {
    if (!text) return null;
    var seg = document.createElement('div');
    seg.className = 'chat-message chat-message-assistant markdown-body chat-turn-segment';
    renderMarkdownInto(seg, text);
    turn.appendChild(seg);
    return seg;
  }

  // Подписи и иконки плашек инструментов.
  var TOOL_LABELS = {
    list_dir: 'Список папки', read_file: 'Читаю файл', write_file: 'Записываю файл',
    edit_file: 'Редактирую файл', delete_file: 'Удаляю файл', rename: 'Переименовываю',
    search_text: 'Ищу в файлах', find_files: 'Ищу файлы', fetch_url: 'Читаю страницу',
    web_search: 'Ищу в интернете', list_context: 'Список контекста',
    read_context: 'Читаю контекст', run_powershell: 'PowerShell',
    ask_user: 'Спрашиваю пользователя',
    create_docx: 'Создаю Word', create_xlsx: 'Создаю Excel'
  };

  // Конструирует плашку статуса вызова инструмента (без вставки в DOM).
  function buildToolStatus(toolName, pathArg) {
    var label = TOOL_LABELS[toolName] || toolName;
    pathArg = pathArg || '';
    if (!pathArg && toolName === 'list_dir') pathArg = '/';
    var isCreateDoc = (toolName === 'create_docx' || toolName === 'create_xlsx');
    var isModify = (toolName === 'write_file' || toolName === 'edit_file' || toolName === 'rename' || isCreateDoc);
    var isDelete = (toolName === 'delete_file');
    var isSearch = (toolName === 'search_text' || toolName === 'find_files');
    var isWeb = (toolName === 'fetch_url' || toolName === 'web_search');

    var el = document.createElement('div');
    el.className = 'chat-tool-status'
                 + (isDelete ? ' chat-tool-status-delete' : (isModify ? ' chat-tool-status-write' : ''));

    var icon = document.createElement('i');
    icon.className = isDelete ? 'bi bi-trash'
                  : toolName === 'rename' ? 'bi bi-arrow-left-right'
                  : toolName === 'create_docx' ? 'bi bi-file-earmark-word'
                  : toolName === 'create_xlsx' ? 'bi bi-file-earmark-excel'
                  : isModify ? 'bi bi-pencil-square'
                  : isSearch ? 'bi bi-search'
                  : isWeb ? 'bi bi-globe'
                  : 'bi bi-wrench-adjustable';
    el.appendChild(icon);
    el.appendChild(document.createTextNode(' ' + label));
    if (pathArg) {
      el.appendChild(document.createTextNode(': '));
      var code = document.createElement('code');
      code.textContent = pathArg;
      el.appendChild(code);
    }
    return el;
  }

  // Добавляет плашку инструмента в конец хода. Сначала закрывает активный
  // сегмент текста (если он есть) — порядок «текст → инструмент → текст».
  function addToolStatus(toolName, pathArg, turn) {
    finalizeStreamingSegment(turn);
    var el = buildToolStatus(toolName, pathArg);
    turn.appendChild(el);
    return el;
  }

  // Плашка-предупреждение в конце хода: ответ обрезан, сработал лимит и т.п.
  // Сервер шлёт { warning: { reason, message } } перед break'ом стрима.
  function addStreamWarning(turn, reason, message) {
    finalizeStreamingSegment(turn);
    var el = document.createElement('div');
    el.className = 'chat-stream-warning';
    if (reason) el.setAttribute('data-warning-reason', reason);
    var icon = document.createElement('i');
    icon.className = 'bi bi-exclamation-triangle';
    el.appendChild(icon);
    el.appendChild(document.createTextNode(' ' + (message || 'Поток прерван')));
    turn.appendChild(el);
    return el;
  }

  // ===== Подтверждение PowerShell-команды =====
  var confirmBlocks = {}; // id -> element

  function addConfirmBlock(id, command, turn) {
    finalizeStreamingSegment(turn);

    var el = document.createElement('div');
    el.className = 'chat-confirm';

    var head = document.createElement('div');
    head.className = 'chat-confirm-head';
    head.innerHTML = '<i class="bi bi-terminal"></i> Выполнить команду PowerShell?';
    el.appendChild(head);

    var pre = document.createElement('pre');
    pre.className = 'chat-confirm-cmd';
    pre.textContent = command || '';
    el.appendChild(pre);

    var actions = document.createElement('div');
    actions.className = 'chat-confirm-actions';

    var runBtn = document.createElement('button');
    runBtn.className = 'btn btn-sm btn-primary';
    runBtn.textContent = 'Выполнить';
    var rejectBtn = document.createElement('button');
    rejectBtn.className = 'btn btn-sm btn-outline-secondary';
    rejectBtn.textContent = 'Отклонить';

    runBtn.addEventListener('click', function() { resolveConfirm(id, true); });
    rejectBtn.addEventListener('click', function() { resolveConfirm(id, false); });

    actions.appendChild(runBtn);
    actions.appendChild(rejectBtn);
    el.appendChild(actions);

    var status = document.createElement('div');
    status.className = 'chat-confirm-status';
    el.appendChild(status);

    confirmBlocks[id] = el;
    turn.appendChild(el);
    return el;
  }

  // Историческая плашка PowerShell-команды (для рендера прошлой переписки):
  // тот же блок, что и live-confirm, но без кнопок и со статусом «выполнено».
  // Точно знать «выполнено/отклонено» из одних только tool_calls нельзя,
  // поэтому показываем нейтральное «✓ Команда отправлена в этом ходе».
  function buildHistoricalPowershell(command) {
    var el = document.createElement('div');
    el.className = 'chat-confirm chat-confirm-history';

    var head = document.createElement('div');
    head.className = 'chat-confirm-head';
    head.innerHTML = '<i class="bi bi-terminal"></i> Команда PowerShell';
    el.appendChild(head);

    var pre = document.createElement('pre');
    pre.className = 'chat-confirm-cmd';
    pre.textContent = command || '';
    el.appendChild(pre);

    return el;
  }

  async function resolveConfirm(id, approved) {
    var el = confirmBlocks[id];
    if (el) {
      el.querySelectorAll('button').forEach(function(b) { b.disabled = true; });
      var st = el.querySelector('.chat-confirm-status');
      if (st) st.textContent = approved ? 'Отправлено…' : '✗ Отклонено';
    }
    try {
      await fetch('/api/chat/confirm', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ id: id, approved: approved })
      });
    } catch (e) { /* бэкенд сам снимет по таймауту */ }
  }

  function updateConfirmStatus(id, status) {
    var el = confirmBlocks[id];
    if (!el) return;
    var st = el.querySelector('.chat-confirm-status');
    if (!st) return;
    if (status === 'running') st.textContent = '⏳ Выполняется…';
    else if (status === 'done') { st.textContent = '✓ Выполнено'; el.classList.add('chat-confirm-done'); }
    else if (status === 'rejected') { st.textContent = '✗ Отклонено'; el.classList.add('chat-confirm-rejected'); }
  }

  // ===== Вопросы пользователю (инструмент ask_user, режим Plan) =====
  // Структура: { id -> { el, questionCount, answers: [строка|null], sent } }.
  // answers параллелен массиву questions[] от сервера. Отправляем на бэк, когда
  // либо все обязательные вопросы получили ответ (нажата «Ответить»), либо
  // пользователь нажал «Пропустить остальные».
  var questionBlocks = {};

  function addQuestionBlock(id, questions, turn) {
    finalizeStreamingSegment(turn);

    var el = document.createElement('div');
    el.className = 'chat-question';

    var head = document.createElement('div');
    head.className = 'chat-question-head';
    head.innerHTML = '<i class="bi bi-question-circle"></i> Модель просит уточнения'
                   + (questions.length > 1 ? ' (' + questions.length + ')' : '');
    el.appendChild(head);

    var state = { el: el, questionCount: questions.length, answers: new Array(questions.length), sent: false };
    questionBlocks[id] = state;

    questions.forEach(function(q, idx) {
      var item = document.createElement('div');
      item.className = 'chat-question-item';

      var qText = document.createElement('div');
      qText.className = 'chat-question-text';
      qText.textContent = (questions.length > 1 ? (idx + 1) + '. ' : '') + (q.question || '');
      item.appendChild(qText);

      var opts = document.createElement('div');
      opts.className = 'chat-question-options';
      (q.options || []).forEach(function(opt) {
        var btn = document.createElement('button');
        btn.className = 'chat-question-option';
        btn.textContent = opt;
        btn.addEventListener('click', function() {
          selectOption(state, item, idx, opt);
        });
        opts.appendChild(btn);
      });
      item.appendChild(opts);

      // Свободный текст — по умолчанию скрыт; показываем, если allow_free_text=true
      // или пользователь кликнул «Свой ответ».
      var freeWrap = document.createElement('div');
      freeWrap.className = 'chat-question-free';
      var freeInput = document.createElement('input');
      freeInput.type = 'text';
      freeInput.className = 'form-control form-control-sm';
      freeInput.placeholder = 'Свой ответ…';
      freeInput.addEventListener('input', function() {
        setAnswer(state, item, idx, freeInput.value.trim() || null);
      });
      freeInput.addEventListener('keydown', function(e) {
        if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); trySubmit(id, false); }
      });
      freeWrap.appendChild(freeInput);
      if (q.allow_free_text) freeWrap.classList.add('chat-question-free-visible');
      else {
        var toggle = document.createElement('button');
        toggle.type = 'button';
        toggle.className = 'chat-question-free-toggle';
        toggle.textContent = 'Свой ответ…';
        toggle.addEventListener('click', function() {
          freeWrap.classList.add('chat-question-free-visible');
          toggle.remove();
          freeInput.focus();
        });
        item.appendChild(toggle);
      }
      item.appendChild(freeWrap);

      var chosen = document.createElement('div');
      chosen.className = 'chat-question-chosen';
      item.appendChild(chosen);

      el.appendChild(item);
    });

    var actions = document.createElement('div');
    actions.className = 'chat-question-actions';

    var sendBtn = document.createElement('button');
    sendBtn.className = 'btn btn-sm btn-primary';
    sendBtn.textContent = 'Ответить';
    sendBtn.disabled = true;
    sendBtn.addEventListener('click', function() { trySubmit(id, false); });

    var skipBtn = document.createElement('button');
    skipBtn.className = 'btn btn-sm btn-outline-secondary';
    skipBtn.textContent = questions.length > 1 ? 'Пропустить остальные' : 'Пропустить';
    skipBtn.addEventListener('click', function() { trySubmit(id, true); });

    actions.appendChild(sendBtn);
    actions.appendChild(skipBtn);
    el.appendChild(actions);

    state.sendBtn = sendBtn;

    var status = document.createElement('div');
    status.className = 'chat-question-status';
    el.appendChild(status);

    turn.appendChild(el);
    return el;
  }

  function selectOption(state, itemEl, idx, value) {
    // Одна кнопка выбрана — подсвечиваем её, гасим предыдущий выбор.
    itemEl.querySelectorAll('.chat-question-option').forEach(function(b) {
      b.classList.toggle('chat-question-option-active', b.textContent === value);
    });
    // При выборе кнопки очищаем свободный ввод (одно из двух).
    var free = itemEl.querySelector('.chat-question-free input');
    if (free) free.value = '';
    setAnswer(state, itemEl, idx, value);
  }

  function setAnswer(state, itemEl, idx, value) {
    state.answers[idx] = value;
    var chosen = itemEl.querySelector('.chat-question-chosen');
    if (chosen) chosen.textContent = value ? ('→ ' + value) : '';
    // Кнопка «Ответить» активна, когда есть ответ хотя бы на первый вопрос
    // (модель разберётся, что часть — пропущено; полное «пропустить всё» — отдельная кнопка).
    var anyAnswered = state.answers.some(function(a) { return a != null && a !== ''; });
    if (state.sendBtn) state.sendBtn.disabled = !anyAnswered;
  }

  async function trySubmit(id, skipAll) {
    var state = questionBlocks[id];
    if (!state || state.sent) return;
    state.sent = true;

    var answers = skipAll
      ? new Array(state.questionCount).fill(null)
      : state.answers.slice();

    // Блокируем все элементы плашки — визуально фиксируем отправленный выбор.
    state.el.querySelectorAll('button, input').forEach(function(b) { b.disabled = true; });
    var st = state.el.querySelector('.chat-question-status');
    if (st) st.textContent = 'Отправлено…';

    try {
      await fetch('/api/chat/answer', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ id: id, answers: answers })
      });
    } catch (e) { /* бэк сам снимет по таймауту */ }
  }

  function updateQuestionStatus(id, status) {
    var state = questionBlocks[id];
    if (!state) return;
    var st = state.el.querySelector('.chat-question-status');
    if (!st) return;
    if (status === 'answered') {
      st.textContent = '✓ Ответы отправлены модели';
      state.el.classList.add('chat-question-done');
    } else if (status === 'timeout') {
      st.textContent = '⌛ Время истекло — модель продолжит на дефолтах';
      state.el.classList.add('chat-question-timeout');
      state.el.querySelectorAll('button, input').forEach(function(b) { b.disabled = true; });
    }
  }

  // ===== Список чатов =====
  function renderChatsList(chats) {
    chatsList.innerHTML = '';
    if (!chats || chats.length === 0) {
      var empty = document.createElement('div');
      empty.className = 'chats-list-empty';
      empty.textContent = 'Чатов пока нет';
      chatsList.appendChild(empty);
      return;
    }
    chats.forEach(function(chat) {
      var item = document.createElement('div');
      item.className = 'chat-item';
      if (chat.id === currentChatId) item.classList.add('active');
      item.setAttribute('data-chat-id', chat.id);

      var title = document.createElement('span');
      title.className = 'chat-item-title';
      title.textContent = chat.title;
      item.appendChild(title);

      var menuBtn = document.createElement('button');
      menuBtn.className = 'chat-item-menu-btn';
      menuBtn.title = 'Действия';
      menuBtn.innerHTML = '<i class="bi bi-three-dots-vertical"></i>';
      menuBtn.addEventListener('click', function(e) {
        e.stopPropagation();
        openContextMenu(menuBtn, chat);
      });
      item.appendChild(menuBtn);

      item.addEventListener('click', function() {
        openChat(chat.id);
      });
      chatsList.appendChild(item);
    });
  }

  // ===== Контекстное меню элемента чата =====
  var contextMenuEl = null;

  function closeContextMenu() {
    if (contextMenuEl && contextMenuEl.parentNode) {
      contextMenuEl.parentNode.removeChild(contextMenuEl);
    }
    contextMenuEl = null;
    document.removeEventListener('mousedown', onDocMouseDown, true);
    window.removeEventListener('resize', closeContextMenu);
    window.removeEventListener('scroll', closeContextMenu, true);
  }

  function onDocMouseDown(e) {
    if (contextMenuEl && !contextMenuEl.contains(e.target)) {
      closeContextMenu();
    }
  }

  function handleContextAction(action, chat) {
    closeContextMenu();
    if (action === 'rename') {
      renameChatFlow(chat);
    } else if (action === 'archive') {
      confirmAction({
        title: 'Архивировать чат',
        message: 'Архивировать чат «' + chat.title + '»?',
        confirmText: 'Архивировать'
      }).then(function(ok) {
        if (!ok) return;
        // TODO: бэкенд для архива
      });
    } else if (action === 'save') {
      saveChatToFile(chat);
    } else if (action === 'delete') {
      confirmAction({
        title: 'Удалить чат',
        message: 'Удалить чат «' + chat.title + '»? Это действие нельзя отменить.',
        confirmText: 'Удалить',
        danger: true
      }).then(function(ok) {
        if (!ok) return;
        deleteChatRequest(chat);
      });
    }
  }

  async function renameChatFlow(chat) {
    var newTitle = await showInputDialog({
      title: 'Переименовать чат',
      initialValue: chat.title,
      confirmText: 'Сохранить'
    });
    if (newTitle == null) return;
    newTitle = newTitle.trim();
    if (!newTitle || newTitle === chat.title) return;

    try {
      var resp = await fetch('/api/chats/' + chat.id, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ title: newTitle })
      });
      if (!resp.ok) {
        var err = await resp.json().catch(function() { return {}; });
        alert('Ошибка: ' + (err.error || 'не удалось переименовать'));
        return;
      }
      await loadChatsList();
    } catch (e) {
      alert('Ошибка сети: ' + e.message);
    }
  }

  // Сохранение чата в файл: пытаемся через File System Access API
  // (нативный Save As с предзаполненным именем); если недоступно — фоллбэк
  // на классический <a download>, при этом браузер в Downloads сам добавит
  // (1), (2) при совпадении имён.
  async function saveChatToFile(chat) {
    var url = '/api/chats/' + chat.id + '/export';
    var rawTitle = (chat.title || '').replace(/[\\/:*?"<>|]/g, '_').trim();
    if (!rawTitle) rawTitle = 'chat-' + chat.id;
    var suggestedName = rawTitle + '.md';

    if (window.showSaveFilePicker) {
      try {
        var handle = await window.showSaveFilePicker({
          suggestedName: suggestedName,
          types: [{
            description: 'DeepSeek chat export (Markdown)',
            accept: { 'text/markdown': ['.md'] }
          }]
        });
        var resp = await fetch(url);
        if (!resp.ok) throw new Error('HTTP ' + resp.status);
        var blob = await resp.blob();
        var writable = await handle.createWritable();
        await writable.write(blob);
        await writable.close();
        return;
      } catch (e) {
        if (e && e.name === 'AbortError') return; // пользователь нажал Cancel
        // прочие ошибки — переходим на фоллбэк
      }
    }

    // Фоллбэк: обычная загрузка. Браузер при коллизии имени в папке
    // загрузок автоматически добавит " (1)", " (2)" и т.д.
    var a = document.createElement('a');
    a.href = url;
    a.download = suggestedName;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
  }

  async function deleteChatRequest(chat) {
    try {
      var resp = await fetch('/api/chats/' + chat.id, { method: 'DELETE' });
      if (!resp.ok) {
        var err = await resp.json().catch(function() { return {}; });
        alert('Ошибка: ' + (err.error || 'не удалось удалить'));
        return;
      }
      delete scrollPositions[chat.id];
      persistScrollPositions();
      if (currentChatId === chat.id) {
        currentChatId = null;
        showEmpty();
        setChatWorkdir(null); // ушли из чата — очищаем поле директории
        renderContextList([]); // и список контекста тоже
        resetSizeIndicator();  // и индикатор размера запроса
      }
      await loadChatsList();
    } catch (e) {
      alert('Ошибка сети: ' + e.message);
    }
  }

  // ===== Универсальные модальные окна =====

  function buildModal(opts, onSubmit) {
    var overlay = document.createElement('div');
    overlay.className = 'app-modal-overlay';

    var modal = document.createElement('div');
    modal.className = 'app-modal';

    var title = document.createElement('div');
    title.className = 'app-modal-title';
    title.textContent = opts.title;
    modal.appendChild(title);

    var body = document.createElement('div');
    body.className = 'app-modal-body';
    modal.appendChild(body);

    var input = null;
    if (opts.input) {
      input = document.createElement('input');
      input.type = 'text';
      input.className = 'app-modal-input';
      input.value = opts.initialValue || '';
      body.appendChild(input);
    } else if (opts.message) {
      var p = document.createElement('p');
      p.textContent = opts.message;
      body.appendChild(p);
    }

    var footer = document.createElement('div');
    footer.className = 'app-modal-footer';

    var cancelBtn = document.createElement('button');
    cancelBtn.type = 'button';
    cancelBtn.className = 'btn btn-secondary btn-sm';
    cancelBtn.textContent = 'Отмена';

    var okBtn = document.createElement('button');
    okBtn.type = 'button';
    okBtn.className = 'btn btn-sm ' + (opts.danger ? 'btn-danger' : 'btn-primary');
    okBtn.textContent = opts.confirmText || 'OK';

    footer.appendChild(cancelBtn);
    footer.appendChild(okBtn);
    modal.appendChild(footer);
    overlay.appendChild(modal);
    document.body.appendChild(overlay);

    function close(result) {
      if (overlay.parentNode) overlay.parentNode.removeChild(overlay);
      document.removeEventListener('keydown', onKey);
      onSubmit(result);
    }

    function onKey(e) {
      if (e.key === 'Escape') {
        e.preventDefault();
        close(null);
      } else if (e.key === 'Enter') {
        e.preventDefault();
        close(input ? input.value : true);
      }
    }

    cancelBtn.addEventListener('click', function() { close(null); });
    okBtn.addEventListener('click', function() {
      close(input ? input.value : true);
    });
    overlay.addEventListener('mousedown', function(e) {
      if (e.target === overlay) close(null);
    });
    document.addEventListener('keydown', onKey);

    if (input) {
      input.focus();
      input.select();
    } else {
      okBtn.focus();
    }
  }

  function showInputDialog(opts) {
    return new Promise(function(resolve) {
      buildModal({
        title: opts.title,
        input: true,
        initialValue: opts.initialValue,
        confirmText: opts.confirmText
      }, resolve);
    });
  }

  function confirmAction(opts) {
    return new Promise(function(resolve) {
      buildModal({
        title: opts.title,
        message: opts.message,
        confirmText: opts.confirmText,
        danger: opts.danger
      }, function(result) { resolve(!!result); });
    });
  }

  function openContextMenu(anchorBtn, chat) {
    closeContextMenu();

    var menu = document.createElement('div');
    menu.className = 'chat-context-menu';

    var items = [
      { action: 'rename',  label: 'Rename' },
      { action: 'archive', label: 'Archive' },
      { action: 'save',    label: 'Save to file' },
      { action: 'delete',  label: 'Delete', danger: true }
    ];

    items.forEach(function(it) {
      var btn = document.createElement('button');
      btn.type = 'button';
      btn.textContent = it.label;
      if (it.danger) btn.classList.add('danger');
      btn.setAttribute('data-action', it.action);
      btn.addEventListener('click', function(e) {
        e.stopPropagation();
        handleContextAction(it.action, chat);
      });
      menu.appendChild(btn);
    });

    document.body.appendChild(menu);

    // Позиционируем: правый край меню выровнен с правым краем кнопки,
    // под кнопкой; если не влезает по высоте — открываем вверх.
    var rect = anchorBtn.getBoundingClientRect();
    var menuRect = menu.getBoundingClientRect();
    var top = rect.bottom + 4;
    if (top + menuRect.height > window.innerHeight - 8) {
      top = rect.top - menuRect.height - 4;
    }
    var left = rect.right - menuRect.width;
    if (left < 8) left = 8;
    menu.style.top = top + 'px';
    menu.style.left = left + 'px';

    contextMenuEl = menu;
    document.addEventListener('mousedown', onDocMouseDown, true);
    window.addEventListener('resize', closeContextMenu);
    window.addEventListener('scroll', closeContextMenu, true);
  }

  async function loadChatsList() {
    try {
      var resp = await fetch('/api/chats');
      if (!resp.ok) return;
      var chats = await resp.json();
      chatsCache = chats || [];
      renderChatsList(chatsCache);
      pruneStaleScrollPositions();
    } catch (e) {
      // тихо игнорируем
    }
  }

  // Удаляем сохранённый scroll для чатов, которых уже нет в БД
  // (например, были удалены в другой вкладке/прошлой сессии).
  function pruneStaleScrollPositions() {
    var validIds = {};
    for (var i = 0; i < chatsCache.length; i++) validIds[chatsCache[i].id] = true;
    var changed = false;
    for (var id in scrollPositions) {
      if (!validIds[id]) {
        delete scrollPositions[id];
        changed = true;
      }
    }
    if (changed) persistScrollPositions();
  }

  function setActiveInList(chatId) {
    var items = chatsList.querySelectorAll('.chat-item');
    items.forEach(function(it) {
      if (parseInt(it.getAttribute('data-chat-id'), 10) === chatId) {
        it.classList.add('active');
      } else {
        it.classList.remove('active');
      }
    });
  }

  function findChatInCache(id) {
    for (var i = 0; i < chatsCache.length; i++) {
      if (chatsCache[i].id === id) return chatsCache[i];
    }
    return null;
  }

  async function openChat(chatId) {
    // Сохраняем scroll текущего чата перед переключением
    saveCurrentScroll();

    // Прикрепления — это «что пойдёт следующим сообщением». При переходе
    // в другой чат их держать смысла нет.
    clearPendingAttachments();

    currentChatId = chatId;
    setActiveInList(chatId);

    // Подставляем рабочую директорию этого чата (или очищаем поле)
    var chatInfo = findChatInCache(chatId);
    var wd = chatInfo ? chatInfo.workingDir : null;
    setChatWorkdir(wd);
    if (wd) revalidateWorkdir(wd, chatId); // живая проверка: вдруг папку удалили

    // Подгружаем список прикреплённых файлов этого чата.
    loadContextList();

    // Считаем размер «следующего запроса» для этого чата и обновляем индикатор.
    refreshSizeForCurrentChat();

    try {
      var resp = await fetch('/api/chats/' + chatId + '/messages');
      if (!resp.ok) {
        clearChat();
        return;
      }
      var messages = await resp.json();

      clearChat();
      if (messages.length === 0) {
        // Пустой чат — показываем заставку
        showEmpty();
        return;
      }

      // История: подряд идущие ассистентские сообщения (раунды tool-loop)
      // объединяем в один визуальный «ход». Между текстом раундов вставляем
      // плашки инструментов, которые модель вызывала в этом ходу.
      var activeAssistantTurn = null;
      messages.forEach(function(m) {
        var d = m.createdAt ? new Date(m.createdAt) : new Date();
        if (m.role !== 'assistant') {
          activeAssistantTurn = null; // любая non-assistant строка закрывает ход
          if (m.role === 'user') addUserMessage(m.content, d);
          return;
        }
        if (!activeAssistantTurn) activeAssistantTurn = createAssistantTurn(d);
        appendAssistantSegment(activeAssistantTurn, m.content);
        if (m.toolCalls && m.toolCalls.length) {
          m.toolCalls.forEach(function(tc) {
            var plate = (tc.name === 'run_powershell')
              ? buildHistoricalPowershell(tc.arg)
              : buildToolStatus(tc.name, tc.arg);
            activeAssistantTurn.appendChild(plate);
          });
        }
      });

      // Восстанавливаем сохранённый scroll для этого чата.
      // Если сохранённой позиции нет — оставляем низ (его выставил addMessage).
      if (Object.prototype.hasOwnProperty.call(scrollPositions, chatId)) {
        chatBody.scrollTop = scrollPositions[chatId];
      }
    } catch (e) {
      clearChat();
    }
  }

  async function createNewChat() {
    // Если где-то в списке уже есть пустой чат — не дублируем, а либо ничего
    // не делаем (если мы уже в нём), либо перекидываем на него.
    var emptyChat = null;
    for (var i = 0; i < chatsCache.length; i++) {
      if (chatsCache[i].messageCount === 0) {
        emptyChat = chatsCache[i];
        break;
      }
    }
    if (emptyChat) {
      if (currentChatId === emptyChat.id) return;
      openChat(emptyChat.id);
      return;
    }

    try {
      var resp = await fetch('/api/chats', { method: 'POST' });
      if (!resp.ok) return;
      var chat = await resp.json();
      // Сохраняем scroll старого чата перед переключением на новый
      saveCurrentScroll();
      currentChatId = chat.id;
      await loadChatsList();
      showEmpty(); // у нового чата сообщений нет — показываем заставку
      setChatWorkdir(null); // новый чат — рабочая директория пока не задана
      clearPendingAttachments();
      renderContextList([]); // у нового чата папка контекста пустая
      // У нового чата истории нет — но системные подсказки уже могут добавиться,
      // если есть workingDir/защищённые пути. Запросим точную оценку.
      refreshSizeForCurrentChat();
    } catch (e) {
      // тихо
    }
  }

  // ===== Прикреплённые файлы (drag & drop в зону ввода) =====
  // Перетащенные текстовые файлы накапливаются в pendingAttachments и
  // уходят на сервер вместе со следующим сообщением (там копируются в
  // папку context/<chatId> и модель читает их инструментом read_context).
  //
  // Картинки идут через OCR (Tesseract.js, см. <script> в index.html):
  // не сохраняются как файлы, а порождают .ocr.txt с распознанным текстом
  // и шапкой о происхождении — модель видит обычное текстовое вложение
  // и понимает, что это распознавание с картинки.
  //
  // pendingAttachments-запись: { name, content, status?, progress?, sourceName?, charCount?, error? }
  //   status: undefined (готовый текстовый файл)
  //         | 'ocr-progress' (идёт распознавание; не отправляется)
  //         | 'ocr-done'     (готово; отправляется)
  //         | 'ocr-empty'    (текст не найден; отправляется как «(текст не найден)» — модель должна это видеть)
  //         | 'ocr-error'    (ошибка OCR; не отправляется)
  var pendingAttachments = []; // [{ name, content, status?, ... }]

  // Языки OCR. Источник истины — window.OcrLanguages, который заполняется в index.html
  // (bootstrap-fetch из /api/ocr/languages при старте, и обновляется модулем настроек
  // Tesseract OCR при добавлении/удалении). Здесь — только геттер с фоллбэком на rus+eng,
  // если bootstrap ещё не успел отработать (первое распознавание сразу после запуска).
  function currentOcrLangs() {
    var arr = window.OcrLanguages;
    if (Array.isArray(arr) && arr.length > 0) return arr;
    return ['rus', 'eng'];
  }

  function isImageFile(file) {
    if (!file) return false;
    if (file.type && file.type.indexOf('image/') === 0) return true;
    return /\.(png|jpe?g|gif|bmp|webp)$/i.test(file.name || '');
  }

  // Office/PDF — бинарник, читать как текст FileReader'ом нельзя. Такие файлы уходят
  // на серверный распаковщик /api/context/extract; там DocumentFormat.OpenXml / ClosedXML /
  // PdfPig достают текст, а сканированный PDF растрируется через PDFtoImage и приходит
  // обратно в виде картинок страниц — их прогоняем через тот же Tesseract.js, что и
  // обычные скриншоты, объединяя результат в один .ocr.txt.
  function isServerExtractableFile(file) {
    if (!file) return false;
    return /\.(docx|xlsx|pdf)$/i.test(file.name || '');
  }
  // Отдельный потолок для бинарных вложений: docx/xlsx/pdf крупнее текстовых —
  // держим ниже серверного лимита AttachmentExtractor.MaxInputBytes (25 МБ),
  // иначе клиент получит 400 после долгой загрузки.
  var SERVER_EXTRACT_MAX_BYTES = 25 * 1024 * 1024;

  function findAttachmentByName(name) {
    for (var i = 0; i < pendingAttachments.length; i++) {
      if (pendingAttachments[i].name === name) return i;
    }
    return -1;
  }

  // Запускает OCR над картинкой. Сразу добавляет placeholder-чип с прогрессом, при готовности
  // подменяет entry.content на текст с шапкой о происхождении.
  function addImageForOcr(file) {
    var ocrName = file.name + '.ocr.txt'; // сохраняем исходное расширение в имени — видно, что это OCR с PNG/JPG
    var entry = {
      name: ocrName,
      content: '',
      status: 'ocr-progress',
      progress: 0,
      sourceName: file.name
    };
    var existingIdx = findAttachmentByName(ocrName);
    if (existingIdx >= 0) pendingAttachments[existingIdx] = entry;
    else pendingAttachments.push(entry);
    renderAttachments();
    runOcr(file, entry).then(function() { renderAttachments(); });
  }

  async function runOcr(file, entry) {
    if (typeof Tesseract === 'undefined') {
      entry.status = 'ocr-error';
      entry.error = 'Tesseract.js не загрузился — проверь соединение с CDN.';
      return;
    }
    try {
      // Снэпшот списка языков на момент запуска OCR — если пользователь в это время поменяет настройки,
      // текущее распознавание досчитается со старым составом, новые применятся к следующей картинке.
      var langs = currentOcrLangs();
      var langsStr = langs.join('+');
      var result = await Tesseract.recognize(file, langsStr, {
        logger: function(m) {
          // Tesseract шлёт статусы: 'loading tesseract core', 'initializing api',
          // 'loading language traineddata', 'initializing tesseract', 'recognizing text'.
          // Нас интересует только финальная фаза — она занимает большую часть времени и имеет progress.
          if (m && m.status === 'recognizing text') {
            entry.progress = Math.round((m.progress || 0) * 100);
            renderAttachments();
          }
        }
      });
      var text = ((result && result.data && result.data.text) || '').trim();
      var header =
        '[Распознано с изображения «' + file.name + '» через OCR, языки: ' + langsStr + ']\n' +
        '[Распознавание автоматическое — возможны ошибки в незнакомых словах, числах, спецсимволах]\n\n';
      if (text) {
        entry.content = header + text;
        entry.status = 'ocr-done';
        entry.charCount = text.length;
      } else {
        entry.content = header + '(текст не найден)';
        entry.status = 'ocr-empty';
      }
    } catch (e) {
      entry.status = 'ocr-error';
      entry.error = (e && e.message) || String(e);
      entry.content = '';
    }
  }

  // Обработка docx/xlsx/pdf: шлём бинарь на сервер, там либо готовый текст, либо
  // (для сканированного PDF) массив картинок страниц, которые дальше уходят в Tesseract.js.
  function addServerExtractFile(file) {
    // Итоговое имя в папке контекста: <file>.txt (для сканированного PDF — переименуем в .ocr.txt позже).
    var targetName = file.name + '.txt';
    var entry = {
      name: targetName,
      content: '',
      status: 'extract-progress',
      progress: 0,
      sourceName: file.name
    };
    var existingIdx = findAttachmentByName(targetName);
    if (existingIdx >= 0) pendingAttachments[existingIdx] = entry;
    else pendingAttachments.push(entry);
    // Убираем возможный старый OCR-вариант того же файла (если пользователь до этого
    // ронял тот же PDF и он ушёл через сканированный путь).
    var ocrIdx = findAttachmentByName(file.name + '.ocr.txt');
    if (ocrIdx >= 0) pendingAttachments.splice(ocrIdx, 1);
    renderAttachments();
    runServerExtract(file, entry).then(function() { renderAttachments(); });
  }

  async function runServerExtract(file, entry) {
    try {
      var form = new FormData();
      form.append('file', file, file.name);
      var resp = await fetch('/api/context/extract', { method: 'POST', body: form });
      if (!resp.ok) {
        var err = await resp.json().catch(function() { return {}; });
        entry.status = 'extract-error';
        entry.error = err.error || ('HTTP ' + resp.status);
        return;
      }
      var data = await resp.json();

      if (data.kind === 'text') {
        var header =
          '[Извлечено из «' + file.name + '» серверным распаковщиком' +
          (/\.pdf$/i.test(file.name) ? ' (встроенный текстовый слой PDF)' : '') + ']\n' +
          '[Форматирование могло упроститься — таблицы, стили, сложная разметка не сохраняются]\n\n';
        var text = String(data.content || '');
        entry.content = header + text;
        entry.charCount = text.length;
        entry.status = 'extract-done';
        return;
      }

      if (data.kind === 'pdf-images') {
        // Сканированный PDF — переименовываем целевой файл в .ocr.txt (сигнал модели о шумности),
        // прогоняем страницы через уже настроенный Tesseract.js.
        var oldName = entry.name;
        entry.name = file.name + '.ocr.txt';
        // Дедуп: если такое имя уже занято прошлым запуском — заменяем его нашей entry.
        var existingOcr = findAttachmentByName(entry.name);
        if (existingOcr >= 0 && pendingAttachments[existingOcr] !== entry) {
          pendingAttachments[existingOcr] = entry;
          // и убираем прежний placeholder с именем .txt
          var oldIdx = findAttachmentByName(oldName);
          if (oldIdx >= 0 && pendingAttachments[oldIdx] !== entry)
            pendingAttachments.splice(oldIdx, 1);
        }
        entry.status = 'ocr-progress';
        entry.progress = 0;
        renderAttachments();

        if (typeof Tesseract === 'undefined') {
          entry.status = 'ocr-error';
          entry.error = 'Tesseract.js не загрузился — проверь соединение с CDN.';
          return;
        }
        var pages = Array.isArray(data.pages) ? data.pages : [];
        if (pages.length === 0) {
          entry.status = 'ocr-empty';
          entry.content =
            '[Сканированный PDF «' + file.name + '»: сервер не смог растрировать страницы]\n\n' +
            '(текст не найден)';
          return;
        }
        var langs = currentOcrLangs();
        var langsStr = langs.join('+');
        var pageTexts = [];
        for (var i = 0; i < pages.length; i++) {
          try {
            var result = await Tesseract.recognize(pages[i], langsStr, {
              logger: function(m) {
                // Прогресс считаем как (готовые страницы + прогресс текущей) / всего.
                if (m && m.status === 'recognizing text') {
                  var perPage = (m.progress || 0);
                  entry.progress = Math.round(((i + perPage) / pages.length) * 100);
                  renderAttachments();
                }
              }
            });
            var t = ((result && result.data && result.data.text) || '').trim();
            pageTexts.push('--- Страница ' + (i + 1) + ' ---\n' + (t || '(пусто)'));
          } catch (e) {
            pageTexts.push('--- Страница ' + (i + 1) + ' ---\n(ошибка OCR: ' + ((e && e.message) || e) + ')');
          }
        }
        var joined = pageTexts.join('\n\n').trim();
        var pageCount = data.pageCount || pages.length;
        var truncatedNote = (pageCount > pages.length)
          ? '[Внимание: в PDF ' + pageCount + ' страниц, распознаны только первые ' + pages.length + ' — увеличь MaxPdfPagesForOcr в AttachmentExtractor, если нужно больше]\n'
          : '';
        var ocrHeader =
          '[Сканированный PDF «' + file.name + '» — растрирован сервером, распознан клиентом через OCR, языки: ' + langsStr + ', страниц: ' + pages.length + ']\n' +
          '[Распознавание автоматическое — возможны ошибки в незнакомых словах, числах, спецсимволах]\n' +
          truncatedNote + '\n';
        entry.content = ocrHeader + (joined || '(текст не найден)');
        entry.charCount = joined.length;
        entry.status = joined ? 'ocr-done' : 'ocr-empty';
        return;
      }

      entry.status = 'extract-error';
      entry.error = 'Неизвестный ответ сервера: kind=' + (data.kind || '?');
    } catch (e) {
      entry.status = 'extract-error';
      entry.error = (e && e.message) || String(e);
    }
  }

  // Есть ли вложения, по которым ещё идёт распознавание/распаковка (Send блокируется).
  function hasOcrInProgress() {
    for (var i = 0; i < pendingAttachments.length; i++) {
      var s = pendingAttachments[i].status;
      if (s === 'ocr-progress' || s === 'extract-progress') return true;
    }
    return false;
  }
  // Лимит прикрепления берётся из настроек (Настройки → Лимиты → Прикреплённые файлы).
  // Дефолт — 1 МБ; читаем на каждую операцию, чтобы изменения применялись без перезагрузки.
  function attachmentMaxBytes() {
    var L = window.AppLimits;
    return (L && L.attachment_max_bytes > 0) ? L.attachment_max_bytes : 1024 * 1024;
  }

  function renderAttachments() {
    if (!chatAttachmentsEl) return;
    chatAttachmentsEl.innerHTML = '';
    if (pendingAttachments.length === 0) {
      chatAttachmentsEl.style.display = 'none';
      return;
    }
    chatAttachmentsEl.style.display = '';
    pendingAttachments.forEach(function(a, idx) {
      var chip = document.createElement('span');
      chip.className = 'chat-attachment-chip';

      var iconClass = 'bi bi-paperclip';
      var label = a.name;

      if (a.status === 'ocr-progress') {
        chip.classList.add('chip-progress');
        iconClass = 'bi bi-arrow-clockwise spin';
        label = 'OCR ' + (a.sourceName || a.name) + ' ' + (a.progress || 0) + '%';
        chip.title = 'Идёт распознавание — отправка сообщения заблокирована до завершения';
      } else if (a.status === 'extract-progress') {
        chip.classList.add('chip-progress');
        iconClass = 'bi bi-arrow-clockwise spin';
        label = 'Извлечение ' + (a.sourceName || a.name);
        chip.title = 'Сервер извлекает текст из документа — подожди завершения';
      } else if (a.status === 'ocr-error') {
        chip.classList.add('chip-error');
        iconClass = 'bi bi-exclamation-triangle';
        label = (a.sourceName || a.name) + ' — ошибка OCR';
        chip.title = 'Ошибка OCR: ' + (a.error || '');
      } else if (a.status === 'extract-error') {
        chip.classList.add('chip-error');
        iconClass = 'bi bi-exclamation-triangle';
        label = (a.sourceName || a.name) + ' — ошибка извлечения';
        chip.title = 'Ошибка серверного извлекателя: ' + (a.error || '');
      } else if (a.status === 'ocr-empty') {
        chip.classList.add('chip-warn');
        iconClass = 'bi bi-eye-slash';
        label = a.name + ' (текст не найден)';
        chip.title = 'OCR: текст не распознан. Файл всё равно будет приложен — модель увидит пометку «(текст не найден)»';
      } else if (a.status === 'ocr-done') {
        iconClass = 'bi bi-card-text';
        label = a.name + ' (' + (a.charCount || 0) + ' симв.)';
        chip.title = 'OCR-результат из «' + (a.sourceName || a.name) + '»';
      } else if (a.status === 'extract-done') {
        iconClass = 'bi bi-file-earmark-text';
        label = a.name + ' (' + (a.charCount || 0) + ' симв.)';
        chip.title = 'Извлечено из «' + (a.sourceName || a.name) + '» серверным распаковщиком';
      } else {
        chip.title = a.name;
      }

      var icon = document.createElement('i');
      icon.className = iconClass;
      chip.appendChild(icon);

      var name = document.createElement('span');
      name.className = 'chat-attachment-chip-name';
      name.textContent = label;
      chip.appendChild(name);

      var close = document.createElement('button');
      close.type = 'button';
      close.className = 'chat-attachment-chip-close';
      close.title = 'Убрать';
      close.innerHTML = '<i class="bi bi-x"></i>';
      close.addEventListener('click', function() {
        pendingAttachments.splice(idx, 1);
        renderAttachments();
      });
      chip.appendChild(close);

      chatAttachmentsEl.appendChild(chip);
    });
  }

  function clearPendingAttachments() {
    if (pendingAttachments.length === 0) return;
    pendingAttachments = [];
    renderAttachments();
  }

  function readFileAsText(file) {
    return new Promise(function(resolve, reject) {
      var reader = new FileReader();
      reader.onload = function() { resolve(String(reader.result || '')); };
      reader.onerror = function() { reject(reader.error || new Error('FileReader error')); };
      reader.readAsText(file, 'UTF-8');
    });
  }

  // Отдельный потолок на размер картинки. attachment_max_bytes (по умолчанию 1 МБ) рассчитан
  // на ТЕКСТОВЫЕ вложения, которые JSON'ом летят на бэк. Скриншоты часто 2–5 МБ — их бинарь
  // не отправляется, OCR-текст получится маленький, поэтому лимит выше и нужен только как
  // sanity-чек (запретить случайно дроп Blu-Ray-кадра на 80 МБ).
  var OCR_IMAGE_MAX_BYTES = 20 * 1024 * 1024;

  async function addFiles(fileList) {
    for (var i = 0; i < fileList.length; i++) {
      var file = fileList[i];
      if (!file) continue;
      // Картинки идут через OCR — не сохраняем сам бинарь, только распознанный текст.
      // Лимит у них свой — текстовый attachment_max_bytes им не подходит.
      if (isImageFile(file)) {
        if (file.size > OCR_IMAGE_MAX_BYTES) {
          alert('Картинка «' + file.name + '» слишком большая (макс. '
            + Math.round(OCR_IMAGE_MAX_BYTES / (1024 * 1024)) + ' МБ).');
          continue;
        }
        addImageForOcr(file);
        continue;
      }
      // Office/PDF: FileReader.readAsText вернёт мусор, поэтому уходим на сервер.
      // Лимит тоже свой — тут байт много (обычно >1 МБ, но <25 МБ Kestrel default).
      if (isServerExtractableFile(file)) {
        if (file.size > SERVER_EXTRACT_MAX_BYTES) {
          alert('Файл «' + file.name + '» слишком большой (макс. '
            + Math.round(SERVER_EXTRACT_MAX_BYTES / (1024 * 1024)) + ' МБ для docx/xlsx/pdf).');
          continue;
        }
        addServerExtractFile(file);
        continue;
      }
      var maxBytes = attachmentMaxBytes();
      if (file.size > maxBytes) {
        alert('Файл «' + file.name + '» слишком большой (макс. ' + Math.round(maxBytes / 1024) + ' КБ).');
        continue;
      }
      try {
        var text = await readFileAsText(file);
        // Дедуп по имени: повторный сброс того же файла заменяет содержимое.
        var existingIdx = -1;
        for (var j = 0; j < pendingAttachments.length; j++) {
          if (pendingAttachments[j].name === file.name) { existingIdx = j; break; }
        }
        var entry = { name: file.name, content: text };
        if (existingIdx >= 0) pendingAttachments[existingIdx] = entry;
        else pendingAttachments.push(entry);
      } catch (e) {
        alert('Не удалось прочитать файл «' + file.name + '»: ' + (e && e.message ? e.message : e));
      }
    }
    renderAttachments();
  }

  if (chatInputZone) {
    // Счётчик чтобы dragleave не моргал при наведении на дочерние элементы зоны.
    var dragDepth = 0;

    chatInputZone.addEventListener('dragenter', function(e) {
      // Реагируем только если тащат файлы (не текст / не элементы страницы).
      if (!e.dataTransfer || !Array.from(e.dataTransfer.types || []).includes('Files')) return;
      e.preventDefault();
      e.stopPropagation();
      dragDepth++;
      chatInputZone.classList.add('dragover');
    });

    chatInputZone.addEventListener('dragover', function(e) {
      if (!e.dataTransfer || !Array.from(e.dataTransfer.types || []).includes('Files')) return;
      e.preventDefault();
      e.stopPropagation();
      e.dataTransfer.dropEffect = 'copy';
    });

    chatInputZone.addEventListener('dragleave', function(e) {
      e.preventDefault();
      e.stopPropagation();
      dragDepth = Math.max(0, dragDepth - 1);
      if (dragDepth === 0) chatInputZone.classList.remove('dragover');
    });

    chatInputZone.addEventListener('drop', function(e) {
      e.preventDefault();
      e.stopPropagation();
      dragDepth = 0;
      chatInputZone.classList.remove('dragover');
      var files = e.dataTransfer && e.dataTransfer.files;
      if (files && files.length) addFiles(files);
    });

    // Случайный промах мимо зоны не должен открывать файл в браузере.
    ['dragover', 'drop'].forEach(function(name) {
      document.addEventListener(name, function(e) {
        if (!chatInputZone.contains(e.target)) e.preventDefault();
      });
    });
  }

  // ===== Список контекста чата (файлы в папке context/<chatId>) =====
  // Чипы над полем — это «что уйдёт со следующим сообщением» (ещё не на сервере).
  // Этот список — «что уже лежит в папке контекста чата».
  function renderContextList(files) {
    if (!contextListEl) return;
    contextListEl.innerHTML = '';

    if (contextOpenBtn) contextOpenBtn.disabled = !files || files.length === 0;

    if (!files || files.length === 0) {
      var empty = document.createElement('div');
      empty.className = 'context-list-empty';
      empty.textContent = 'Перетащите файл на поле ввода';
      contextListEl.appendChild(empty);
      return;
    }

    files.forEach(function(name) {
      var item = document.createElement('div');
      item.className = 'context-item';
      item.title = name;

      var icon = document.createElement('i');
      icon.className = 'bi bi-file-earmark-text';
      item.appendChild(icon);

      var nameEl = document.createElement('span');
      nameEl.className = 'context-item-name';
      nameEl.textContent = name;
      item.appendChild(nameEl);

      var remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'context-item-remove';
      remove.title = 'Удалить файл из контекста';
      remove.innerHTML = '<i class="bi bi-x"></i>';
      remove.addEventListener('click', function(e) {
        e.stopPropagation();
        removeContextFile(name);
      });
      item.appendChild(remove);

      contextListEl.appendChild(item);
    });
  }

  async function loadContextList() {
    if (currentChatId == null) { renderContextList([]); return; }
    try {
      var resp = await fetch('/api/chats/' + currentChatId + '/context');
      if (!resp.ok) { renderContextList([]); return; }
      var data = await resp.json();
      renderContextList(data.files || []);
    } catch (e) {
      renderContextList([]);
    }
  }

  async function removeContextFile(name) {
    if (currentChatId == null) return;
    try {
      var resp = await fetch('/api/chats/' + currentChatId + '/context?name='
        + encodeURIComponent(name), { method: 'DELETE' });
      if (!resp.ok) {
        var err = await resp.json().catch(function() { return {}; });
        alert('Не удалось удалить файл: ' + (err.error || 'ошибка'));
        return;
      }
      loadContextList();
    } catch (e) {
      alert('Ошибка сети: ' + e.message);
    }
  }

  async function openContextFolder() {
    if (currentChatId == null || (contextOpenBtn && contextOpenBtn.disabled)) return;
    try {
      var resp = await fetch('/api/chats/' + currentChatId + '/context/open', { method: 'POST' });
      if (!resp.ok) {
        var err = await resp.json().catch(function() { return {}; });
        alert(err.error || 'Не удалось открыть папку');
      }
    } catch (e) {
      alert('Ошибка сети: ' + e.message);
    }
  }

  if (contextOpenBtn) {
    contextOpenBtn.addEventListener('click', openContextFolder);
  }

  // ===== Отправка / остановка =====
  // Во время стрима кнопка-отправка превращается в «■ Стоп». Клик по ней
  // (или повторный Enter — заблокирован) прерывает запрос: на сервере отменяется
  // запрос к DeepSeek, накопленный текст сохраняется в историю.
  var streamCtrl = null;          // активный AbortController текущего стрима
  var isStreaming = false;        // флаг для onSendOrStop / блокировки Enter
  var SEND_ICON_HTML = '<i class="bi bi-arrow-up"></i>';
  var STOP_ICON_HTML = '<i class="bi bi-stop-fill"></i>';

  // Подпись индикатора по умолчанию и для режима ожидания подтверждения PowerShell.
  // Меняется в стрим-цикле: parsed.confirm → "выбор", parsed.confirmStatus → обратно.
  var THINKING_LABEL_DEFAULT = 'Модель отвечает…';
  var THINKING_LABEL_CONFIRM = 'Для продолжения сделайте выбор';

  function setThinkingBarLabel(text) {
    if (!chatThinkingBar) return;
    var el = chatThinkingBar.querySelector('.thinking-label');
    if (el) el.textContent = text;
  }

  // ===== Обратный отсчёт ожидания подтверждения PowerShell =====
  // Сервер ждёт нажатия пользователя не дольше powershell_confirm_timeout_seconds.
  // Чтобы пользователь видел оставшееся время, во время ожидания добавляем к
  // подписи «Для продолжения сделайте выбор» убывающий счётчик MM:SS.
  var confirmCountdownTimer = null;

  function formatCountdown(secs) {
    if (secs < 0) secs = 0;
    var m = Math.floor(secs / 60);
    var s = secs % 60;
    return m + ':' + (s < 10 ? '0' + s : s);
  }

  function startConfirmCountdown(seconds) {
    stopConfirmCountdown(); // на случай, если предыдущий ещё крутится
    var remaining = Math.max(0, Math.floor(seconds || 0));
    var render = function() {
      setThinkingBarLabel(THINKING_LABEL_CONFIRM + ' · ' + formatCountdown(remaining));
    };
    render();
    if (remaining <= 0) return; // нечего тикать
    confirmCountdownTimer = setInterval(function() {
      remaining -= 1;
      if (remaining <= 0) {
        remaining = 0;
        render();
        stopConfirmCountdown(); // сервер пришлёт rejected — он переставит подпись
        return;
      }
      render();
    }, 1000);
  }

  function stopConfirmCountdown() {
    if (confirmCountdownTimer != null) {
      clearInterval(confirmCountdownTimer);
      confirmCountdownTimer = null;
    }
  }

  function enterStreamingUI() {
    isStreaming = true;
    sendBtn.innerHTML = STOP_ICON_HTML;
    sendBtn.title = 'Остановить';
    sendBtn.classList.add('btn-send-stop');
    sendBtn.disabled = false; // в режиме стопа кнопка кликабельна
    // Полоска с тремя пульсирующими точками над полем ввода — всегда в зоне внимания.
    // На старте каждого хода возвращаем подпись по умолчанию (на случай, если
    // прошлый ход завершился во время ожидания подтверждения).
    setThinkingBarLabel(THINKING_LABEL_DEFAULT);
    if (chatThinkingBar) chatThinkingBar.style.display = '';
    // Появление полоски укорачивает chatBody на её высоту — последний пузырь
    // (сообщение пользователя) уходит под полоску. Подтягиваем скролл к самому
    // низу безусловно: пользователь только что отправил сообщение и ожидает
    // увидеть ответ внизу.
    forceScrollToBottom();
  }

  function leaveStreamingUI() {
    isStreaming = false;
    streamCtrl = null;
    sendBtn.innerHTML = SEND_ICON_HTML;
    sendBtn.title = 'Отправить';
    sendBtn.classList.remove('btn-send-stop');
    sendBtn.disabled = false;
    if (chatThinkingBar) chatThinkingBar.style.display = 'none';
    stopConfirmCountdown();
    setThinkingBarLabel(THINKING_LABEL_DEFAULT);
  }

  function stopStreaming() {
    if (streamCtrl) {
      try { streamCtrl.abort(); } catch (e) { /* уже остановлен */ }
    }
  }

  // ===== Отправка сообщения =====
  async function sendMessage() {
    var text = textarea.value.trim();
    if (!text) return;

    // Если хотя бы одна картинка ещё OCR-ится — не пускаем, иначе текст уйдёт без распознания.
    if (hasOcrInProgress()) {
      alert('Идёт распознавание текста с картинки. Подожди завершения или удали картинку из вложений.');
      return;
    }

    var model = getSelectedModel();
    var mode = getSelectedMode();

    addUserMessage(text, new Date());
    textarea.value = '';
    textarea.style.height = 'auto';

    // Создаём только пустой контейнер «хода» (без видимого сегмента).
    // Первый сегмент появится лениво при первом контенте/инструменте/конфирме —
    // до этого момента ничего не отрисовываем (статус ожидания показывает
    // полоска chat-thinking-bar над полем ввода).
    var turn = createAssistantTurn(new Date());
    // Только что отправили — гарантированно у низа и оставляем авто-скролл активным.
    forceScrollToBottom();

    // Если в потоке случилась ошибка — превращаем активный сегмент в красную плашку.
    function showStreamError(message) {
      finalizeStreamingSegment(turn);
      var err = document.createElement('div');
      err.className = 'chat-message chat-message-assistant chat-message-error';
      err.textContent = message;
      turn.appendChild(err);
    }

    // Готовим AbortController и переключаем кнопку в режим «Стоп».
    streamCtrl = new AbortController();
    enterStreamingUI();

    try {
      var th = getThinking();
      var body = {
        model: model,
        mode: mode,
        message: text,
        thinking: th.thinking,
        reasoningEffort: th.effort
      };
      if (currentChatId != null) body.chatId = currentChatId;
      if (workingDir) body.workingDir = workingDir;
      // На бэк уходят только готовые вложения. OCR-ошибки/in-progress отсеиваем (на этом этапе
      // in-progress быть не должно — мы выше блокируем sendMessage, но фильтр на всякий случай).
      // Шлём бэку только { name, content } — статусные поля локальные.
      var attachmentsToSend = [];
      for (var i = 0; i < pendingAttachments.length; i++) {
        var a = pendingAttachments[i];
        // Отсеиваем всё, что ещё крутится или упало с ошибкой: OCR-этапы и серверное извлечение.
        if (a.status === 'ocr-progress' || a.status === 'ocr-error') continue;
        if (a.status === 'extract-progress' || a.status === 'extract-error') continue;
        attachmentsToSend.push({ name: a.name, content: a.content });
      }
      var hadAttachments = attachmentsToSend.length > 0;
      if (hadAttachments) body.attachments = attachmentsToSend;

      // Прикрепления уходят с этим же запросом — очищаем зону ввода сразу.
      clearPendingAttachments();

      var response = await fetch('/api/chat/stream', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
        signal: streamCtrl.signal
      });

      if (!response.ok) {
        var errData = await response.json();
        showStreamError(errData.error || ('Ошибка ' + response.status));
        return;
      }

      var reader = response.body.getReader();
      var decoder = new TextDecoder();
      var buffer = '';

      while (true) {
        var result = await reader.read();
        if (result.done) break;

        buffer += decoder.decode(result.value, { stream: true });

        var lines = buffer.split('\n');
        buffer = lines.pop() || '';

        for (var i = 0; i < lines.length; i++) {
          var line = lines[i];
          if (!line.startsWith('data: ')) continue;

          var json = line.substring(6);
          if (json === '[DONE]') continue;

          try {
            var parsed = JSON.parse(json);
            if (parsed.error) {
              showStreamError(parsed.error);
              return;
            }
            if (parsed.chatId != null && currentChatId == null) {
              currentChatId = parsed.chatId;
              // Чат только что создан сервером — перечитываем список
              loadChatsList();
            }
            if (parsed.warning) {
              // Ответ был прерван по объективной причине (max_tokens / content_filter
              // / max_rounds) — вставляем заметную плашку в самый низ хода.
              addStreamWarning(turn, parsed.warning.reason, parsed.warning.message);
              maybeAutoScroll();
            }
            if (parsed.tool) {
              // Модель вызвала файловый инструмент — закрываем активный сегмент
              // и вставляем плашку после уже сказанного текста.
              addToolStatus(parsed.tool, parsed.arg, turn);
              maybeAutoScroll();
            }
            if (parsed.confirm) {
              // Модель просит выполнить PowerShell-команду — спрашиваем подтверждение.
              addConfirmBlock(parsed.confirm.id, parsed.confirm.command, turn);
              // Меняем подпись индикатора + запускаем убывающий счётчик от лимита
              // ожидания. Если AppLimits ещё не пришли — фоллбэк на дефолт 300.
              var confirmTimeout = (window.AppLimits && window.AppLimits.powershell_confirm_timeout_seconds) || 300;
              startConfirmCountdown(confirmTimeout);
              maybeAutoScroll();
            }
            if (parsed.confirmStatus) {
              updateConfirmStatus(parsed.confirmStatus.id, parsed.confirmStatus.status);
              // Любой статус (running / done / rejected) означает, что выбор
              // сделан и стрим продолжается — гасим счётчик и возвращаем подпись.
              stopConfirmCountdown();
              setThinkingBarLabel(THINKING_LABEL_DEFAULT);
              maybeAutoScroll();
            }
            if (parsed.question) {
              // Режим Plan: модель просит уточнения через ask_user.
              // Ждём ответа с тем же таймаутом, что и подтверждение PowerShell.
              addQuestionBlock(parsed.question.id, parsed.question.questions || [], turn);
              var qTimeout = (window.AppLimits && window.AppLimits.powershell_confirm_timeout_seconds) || 300;
              startConfirmCountdown(qTimeout);
              maybeAutoScroll();
            }
            if (parsed.questionStatus) {
              updateQuestionStatus(parsed.questionStatus.id, parsed.questionStatus.status);
              stopConfirmCountdown();
              setThinkingBarLabel(THINKING_LABEL_DEFAULT);
              maybeAutoScroll();
            }
            if (parsed.requestSize) {
              updateSizeIndicator(parsed.requestSize);
            }
            if (parsed.content) {
              // Во время стрима — plain text (быстрый append, без перепарсинга Markdown).
              appendStreamChunk(turn, parsed.content);
              maybeAutoScroll();
            }
          } catch (e) {
            // пропускаем битые строки
          }
        }
      }

      // Стрим завершён успешно — финализируем последний сегмент (Markdown).
      finalizeStreamingSegment(turn);
      maybeAutoScroll();

      // Обновляем порядок в списке (updated_at чата сдвинулся)
      loadChatsList();
      // Если этим ходом прикрепили файлы — они уже в папке, обновим список контекста.
      if (hadAttachments) loadContextList();
    } catch (e) {
      if (e && e.name === 'AbortError') {
        // Пользователь нажал «Стоп». Если в активном сегменте есть текст — рендерим
        // его как markdown; если совсем пусто — заменяем на пометку «остановлен».
        var lastSeg = turn.lastElementChild;
        var hasText = lastSeg
          && lastSeg.classList.contains('chat-turn-segment')
          && (lastSeg.textContent || '').length > 0;
        if (hasText) {
          finalizeStreamingSegment(turn);
        } else {
          if (lastSeg && lastSeg.classList.contains('chat-turn-segment')) lastSeg.remove();
          var stopped = document.createElement('div');
          stopped.className = 'chat-message chat-message-assistant chat-turn-segment';
          stopped.textContent = '(ответ остановлен)';
          turn.appendChild(stopped);
        }
        turn.classList.add('chat-turn-stopped');
        loadChatsList();
        if (hadAttachments) loadContextList();
      } else {
        showStreamError('Ошибка сети: ' + e.message);
      }
    } finally {
      leaveStreamingUI();
    }
  }

  // ===== Привязка событий =====
  // Одна кнопка с двумя ролями: отправить (когда не идёт стрим) / остановить (когда идёт).
  sendBtn.addEventListener('click', function() {
    if (isStreaming) stopStreaming();
    else sendMessage();
  });

  textarea.addEventListener('keydown', function(e) {
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      if (isStreaming) return; // во время стрима Enter не отправляет
      sendMessage();
    }
  });

  if (newChatBtn) {
    newChatBtn.addEventListener('click', createNewChat);
  }

  // ===== Перемотка чата =====
  var scrollTopBtn = document.getElementById('scrollTopBtn');
  var scrollBottomBtn = document.getElementById('scrollBottomBtn');

  if (scrollTopBtn) {
    scrollTopBtn.addEventListener('click', function() {
      chatBody.scrollTo({ top: 0, behavior: 'smooth' });
    });
  }
  if (scrollBottomBtn) {
    scrollBottomBtn.addEventListener('click', function() {
      chatBody.scrollTo({ top: chatBody.scrollHeight, behavior: 'smooth' });
    });
  }

  // ===== Экспортируем API наружу для других модулей (импорт) =====
  window.ChatApp = {
    refreshList: loadChatsList,
    openChat: openChat,
    // Пересчитать индикатор «N%» для текущего чата (например, после смены лимита).
    refreshSize: refreshSizeForCurrentChat
  };

  // Сохраняем scroll текущего чата при закрытии вкладки / перезагрузке
  window.addEventListener('beforeunload', saveCurrentScroll);

  // ===== Старт =====
  loadChatsList();
  renderContextList([]); // подсказка «откройте чат», пока ни один не выбран
})();
