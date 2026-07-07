# DeepSeekChat

[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

Настольный клиент для работы с DeepSeek API под Windows. WPF + WebView2, локальная база чатов на SQLite, вызовы инструментов (файлы, PowerShell, веб-поиск Tavily).

## Скачать / Download

- **Installer (.exe):** [DeepSeekChat-Setup.exe](https://github.com/sikorskiy50205/DeepSeekChat/releases/latest/download/DeepSeekChat-Setup-1.1.0.exe)
- **Portable (.zip):** [DeepSeekChat-Portable.zip](https://github.com/sikorskiy50205/DeepSeekChat/releases/latest/download/DeepSeekChat-Portable-1.1.0.zip)
- **YouTube:** [Нейросеть AI DeepSeek для работы и дома](https://youtu.be/zaieSM1iryM)
- **YouTube:** [AI DeepSeekChat - глобальное обновление!](https://youtu.be/fhqiMUqCYC0)

---

## Русский

### О приложении

DeepSeekChat — десктоп-клиент DeepSeek для Windows. Под капотом — WPF-окно с WebView2, в нём крутится локальный ASP.NET Core сервер с веб-интерфейсом чата. Вся история и настройки хранятся в SQLite на машине пользователя, в облако ничего не уходит, кроме самих запросов к API DeepSeek (и к Tavily, если включён веб-поиск).

### Возможности

- **Режимы**: Chat / Code / Custom — у каждого свой системный промпт, temperature, top_p, max_tokens, штрафы. Плюс общий системный промпт поверх всех режимов.
- **Thinking mode** (DeepSeek `reasoning_effort: high/max`).
- **Инструменты**: чтение/запись/правка файлов, list_dir, fetch_url, PowerShell, веб-поиск Tavily, прикреплённые файлы контекста.
- **Рабочая директория чата** — все файловые операции жёстко привязаны к ней (защита установки приложения).
- **Защищённые пути** — задаются глобально, модель не сможет их изменить/удалить.
- **Сжатие истории** в шапке: оставляет последние N tool-вызовов, остальное чистит.
- **Экспорт/импорт чатов** в Markdown с фронтматтером (формат v3 сохраняет последние 25 tool-вызовов, чтобы после импорта модель видела свой контекст инструментов).
- **Темы**: светлая / тёмная, выбор запоминается.
- **Полноэкранный режим**: `Ctrl + D`.
- **Portable-режим**: если рядом с `.exe` положить папку `data/`, всё хранится в ней; иначе — в `%LocalAppData%\DeepSeekChat\`.
- **Локальный счётчик Tavily**, проверка баланса DeepSeek, drag-and-drop файлов с OCR картинок (Tesseract.js).

### Новое

- **Режим Plan** — перед выполнением задачи модель в три этапа уточняет детали → строит план → выполняет. Вместо того чтобы угадывать недостающие данные, она задаёт вопросы через новый инструмент `ask_user` (варианты ответов, опциональный свободный ввод, таймаут ожидания — по образцу подтверждения PowerShell-команд).
- **Работа с документами Word / Excel / PDF**:
  - модель может создавать `.docx` и `.xlsx`, читать текст из PDF (включая распознавание через перевод страниц в картинки);
  - модель может читать существующие `.docx`/`.xlsx`/`.pdf` файлы прямо из рабочей директории чата;
  - настраиваемое оформление создаваемых docx-документов: шрифт, размер текста, межстрочный интервал, выравнивание по ширине, отступ красной строки, размер и ориентация страницы, поля (раздельно сверху/снизу/слева/справа);
  - в контенте понимается Markdown: заголовки, маркированные/нумерованные списки (включая вложенность), таблицы, жирный/курсив;
  - новое окно **Настройки → Документ Word** с описанием всех параметров создания документа.
- **Индикатор режима** над полем ввода — плашка показывает, каким режимом обработки (Thinking/high, Chat/Code и т.п.), какой моделью и с каким текущим % сжатия истории будет обработано следующее сообщение.
- **Модель знает текущую дату** — в системный промпт добавлен блок с актуальными датой и временем.

### Установка

**Installer**: скачать `DeepSeekChat-Setup.exe` и запустить. Программа ставится в `Program Files`, данные хранятся в `%LocalAppData%\DeepSeekChat\`.

**Portable**: скачать `DeepSeekChat-portable.zip`, распаковать в любую папку, запустить `DeepSeekChat.Desktop.exe`. Все данные (БД, логи, WebView2-профиль, настройки) лягут в подпапку `data/` рядом с `.exe`.

### Требования

- Windows 10 / 11.
- WebView2 Runtime — обычно уже стоит в системе; если нет, установщик WebView2 от Microsoft бесплатный.

### Первый запуск

1. Открыть **Настройки → Подключение**, вставить ключ DeepSeek API.
2. (Опционально) Вставить ключ Tavily и включить веб-поиск.
3. Создать чат, при необходимости задать рабочую директорию (кнопка «+» вверху).

### Сборка из исходников

Нужен **.NET 9 SDK**.

```powershell
dotnet build
dotnet run --project DeepSeekChat.Desktop
```

### Структура решения

- `DeepSeekChat/` — ASP.NET Core веб-приложение (бэкенд + UI в `wwwroot/`).
- `DeepSeekChat.Desktop/` — WPF-обёртка, хостит сервер и WebView2.

### Лицензия

Проект распространяется под лицензией [Apache License, Version 2.0](LICENSE).

Copyright 2026 sikorskiy50205

---

## English

### About

DeepSeekChat is a Windows desktop client for the DeepSeek API. A WPF window hosts a local ASP.NET Core server inside WebView2. All chat history and settings live in a local SQLite database — nothing is uploaded anywhere except the actual requests to the DeepSeek API (and to Tavily if web search is enabled).

### Features

- **Modes**: Chat / Code / Custom — each with its own system prompt, temperature, top_p, max_tokens, penalties. Plus a common system prompt applied on top of every mode.
- **Thinking mode** (DeepSeek `reasoning_effort: high/max`).
- **Tools**: read/write/edit files, list_dir, fetch_url, PowerShell, Tavily web search, context attachments.
- **Per-chat working directory** — all file operations are scoped to it (protects the app install).
- **Protected paths** — globally configured, the model can't modify or delete them.
- **History compaction** from the header: keeps the last N tool calls, drops the rest.
- **Chat export / import** as Markdown with frontmatter (format v3 preserves the last 25 tool calls so the model still sees its tool context after re-import).
- **Themes**: light / dark, choice is remembered.
- **Fullscreen**: `Ctrl + D`.
- **Portable mode**: if a `data/` folder sits next to the `.exe`, everything is stored there; otherwise in `%LocalAppData%\DeepSeekChat\`.
- **Local Tavily usage counter**, DeepSeek balance check, drag-and-drop with image OCR (Tesseract.js).

### What's new

- **Plan mode** — before executing a task, the model clarifies details → builds a plan → executes, in three stages. Instead of guessing missing details, it asks questions via a new `ask_user` tool (answer options, optional free-text input, a response timeout — modeled after the PowerShell command confirmation prompt).
- **Word / Excel / PDF document support**:
  - the model can create `.docx` and `.xlsx` files, and read text from PDFs (including recognition by rendering pages as images);
  - the model can read existing `.docx`/`.xlsx`/`.pdf` files directly from the chat's working directory;
  - configurable formatting for generated docx documents: font, text size, line spacing, justified alignment, first-line indent, page size and orientation, margins (top/bottom/left/right set independently);
  - Markdown is understood in content: headings, bulleted/numbered lists (including nesting), tables, bold/italic;
  - a new **Settings → Word Document** window describing all document-creation parameters.
- **Mode indicator** above the input field — a badge shows which processing mode (Thinking/high, Chat/Code, etc.), which model, and what current history-compaction % will be used for the next message.
- **The model knows the current date** — the system prompt now includes a block with the current date and time.

### Install

**Installer**: download `DeepSeekChat-Setup.exe` and run it. App goes to `Program Files`, data lives in `%LocalAppData%\DeepSeekChat\`.

**Portable**: download `DeepSeekChat-portable.zip`, unpack anywhere, run `DeepSeekChat.Desktop.exe`. All data (DB, logs, WebView2 profile, settings) goes into a `data/` subfolder next to the `.exe`.

### Requirements

- Windows 10 / 11.
- WebView2 Runtime — usually preinstalled; otherwise Microsoft's free runtime installer.

### First run

1. Open **Settings → Connection**, paste your DeepSeek API key.
2. (Optional) Paste your Tavily key and enable web search.
3. Create a chat, optionally set a working directory (the `+` button at the top).

### Build from source

Requires **.NET 9 SDK**.

```powershell
dotnet build
dotnet run --project DeepSeekChat.Desktop
```

### Solution layout

- `DeepSeekChat/` — ASP.NET Core web app (backend + UI in `wwwroot/`).
- `DeepSeekChat.Desktop/` — WPF shell that hosts the server and WebView2.

### License

Licensed under the [Apache License, Version 2.0](LICENSE).

Copyright 2026 sikorskiy50205
