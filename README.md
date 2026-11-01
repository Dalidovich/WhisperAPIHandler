# WhisperAPIHandler

Локальный ASP.NET Core API для распознавания речи через Whisper.net. Один экземпляр сервиса загружает одну модель `ggml-large-v3-turbo` и последовательно обрабатывает аудио от нескольких приложений.

## Запуск

Требуется .NET 9 SDK для разработки. При первом запуске API скачивает модель в папку `models` рядом с приложением. На Windows для Vulkan нужен установленный драйвер видеокарты; если Vulkan или подходящая видеокарта недоступны, сервис запускает CPU-бэкенд.

```powershell
dotnet run --project src/WhisperAPIHandler.Api
```

По умолчанию API слушает `http://127.0.0.1:5080`. Параметр `Whisper.Backend` в `appsettings.json` выбирает `Vulkan` (по умолчанию), `Cuda` или `Cpu`. Там же задаются `GpuName`, `CpuThreads`, `Language` и `MaxAudioBytes`; адрес сервера и порт находятся в секции `Server`. Пустой `GpuName` выбирает первую дискретную Vulkan-карту с fp16. CUDA поддерживается на Windows x64: при выборе режима необходимые runtime-библиотеки загружаются рядом с приложением, кэш CUDA также остаётся в папке приложения. На других платформах выбор CUDA приводит к откату на CPU.

Публикация Windows x64 включает CUDA runtime Whisper и поэтому заметно крупнее; сами библиотеки NVIDIA скачиваются в `runtime/cuda` только при запуске с `Backend: Cuda`.

После запуска открой `http://127.0.0.1:5080/swagger`, выбери `POST /api/transcriptions`, нажми **Try it out**, выбери язык и файл, затем **Execute**. Тестовая запись находится в [samples/test-audio.ogg](samples/test-audio.ogg).

Скрипт создаёт self-contained single-file публикацию в `publish/<RID>`. По умолчанию это Windows x64; Linux x64 выбирается параметром:

```powershell
.\build-single-exe.ps1
.\build-single-exe.ps1 -Runtime linux-x64
```

В выходной папке лежит один исполняемый файл приложения и `runtimes/` с нативными библиотеками CPU/Vulkan, а для Windows x64 — также CUDA. Нативные библиотеки не распаковываются во временные каталоги. Скрипт сохраняет `appsettings.json` и уже скачанную модель между сборками. Модель загружается рядом с приложением при первом запуске.

## API

`GET /health` возвращает `{"status":"ready"}` после загрузки модели.

`POST /api/transcriptions` принимает необработанные байты аудиофайла в теле запроса. Поддерживаются PCM WAV и Ogg/Opus. Аудио преобразуется в PCM 16 кГц mono в памяти; запросы сериализуются, временные файлы не создаются.

```powershell
curl.exe -X POST "http://127.0.0.1:5080/api/transcriptions?language=auto" `
  -H "Content-Type: audio/ogg" `
  --data-binary "@voice.ogg"
```

Параметр `language` необязателен: `auto` (по умолчанию), `ru` или `en`. Ответ содержит текст, язык, длительность и фактический бэкенд:

```json
{
  "text": "Пример распознанного текста.",
  "language": "ru",
  "durationSeconds": 3.2,
  "backend": "Vulkan (NVIDIA GeForce ...)"
}
```

Неподдерживаемый или повреждённый файл возвращает HTTP 400; превышение `MaxAudioBytes` — HTTP 413.
