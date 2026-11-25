# Контекст проекта: демо SitecoreAI + CDP + Personalize + AI Memory

> Перенесено из чата в Claude (claude.ai), 24–25.11.2026. Используй этот файл как исходный контекст для работы.

## Цель
Доклад/презентация: показать, как **AI memory** (ИИ извлекает и хранит факты о пользователе, аналог Weaviate Engram — собственная система Сергея) усиливает персонализацию в **SitecoreAI (бывш. XM Cloud) + Sitecore CDP + Sitecore Personalize**.
Есть полные лицензии SitecoreAI, CDP и Personalize от компании.

## Принятое решение
- Готового e-commerce демо (корзина/checkout) на SitecoreAI + Content SDK публично нет (PLAY! Shop / Sitecore.Demo.Edge — XM 10.4 + JSS + OrderCloud, не портировать).
- Выбрана **travel-вертикаль** из `https://github.com/Sitecore/sai-example-industry-verticals` — сайт авиакомпании **Skywings**. Причина: долгий путь к покупке и много «фактов из разговора», транзакция не нужна.
- Альтернативы на будущее: SYNC (`Sitecore/xmcloud-starter-js`, `examples/kit-nextjs-product-listing`) для e-commerce, Alaris (automotive), Solterra (контент).

## Что внутри travel-вертикали (проверено по коду, коммит от 13.03.2026)
- Путь приложения: `industry-verticals/travel`, имя сайта: `skywings`.
- Стек: `@sitecore-content-sdk/nextjs` ^1.2.1, `@sitecore-cloudsdk/core|events` ^0.5.1, Next.js 15 (pages router), Tailwind/shadcn, `@sitecore-search/react`.
- `src/Bootstrap.tsx` инициализирует CloudSDK (VIEW-события) **только в production и только в normal mode** — в `npm run dev` события CDP не уходят. `src/middleware.ts`: Multisite + Redirects + PersonalizeMiddleware (в dev по умолчанию выключен).
- Компоненты: article-details/listing, deals, destination-details, destination-listing, hero-banner, promo, search-results, selected-articles, selected-destinations, subscribe и др.
- Направления (`/sitecore/content/industry-verticals/skywings/home/Destinations`): Paris, Phuket, New York, Vancouver, Barcelona, Bali, Singapore, Tokyo, London.
- Поля DestinationPage: Title, ShortDescription, Content, Country, Continent, Label (напр. Beach), Rating, NumberOfReviews, Temperatures, TripDuration, TripPeriods; Flight Info: Airports, Price, FlightTime, **DirectFlights**; Quick Facts: Visa, TimeZone, Currency, Language; Linked: Activities, Weather, TravelTips, Hotels, Highlights.
- Hotel: Title, Description, PopularOptions, PriceRange (нет familyFriendly/adultsOnly/vegetarian — нужно добавить).
- Блог: в т.ч. Dubai, Abu Dhabi, Doha, Gulf Getaways, несколько статей про Бали.
- `FlightTime` сейчас «from US West Coast» — переписать под вылет из DXB.
- Сериализация: `deployItems: Project.IndustryVerticals` (IAR: шаблоны, рендеринги, tenant и корни сайтов), post-actions SCS: `Project.Travel-Content`, `Project.Travel-Media` (`authoring/items/industry-verticals/sites/skywings/*.module.json`).

## Как развернуть (runbook)
0. Отдельное **non-production окружение** (напр. `ai-memory-demo`), Admin в Cloud Portal, GitHub, Node 22.
1. «Use this template» → свой репозиторий. В `xmcloud.build.json`: `enabled: false` для nextjsstarter, luxury-retail, healthcare, energy; оставить `travel`; заменить `jssDeploymentSecret` на свой. `postActions.scsModules` в первый раз не трогать.
2. Cloud Portal → Deploy → Create environment → GitHub repo/branch → Build and deploy (~20–40 мин). Проверить в логе deploy items и SCS post-actions. Если включён split deployment — вручную добавить editing host `travel`.
3. В SitecoreAI: проверить `/sitecore/content/industry-verticals/skywings`, открыть сайт Skywings в Page builder. **Назначить Analytics identifier** (Sites → Skywings → Settings → Analytics and personalization) — сайт пришёл сериализацией, сам может не назначиться. **Опубликовать** сайт целиком в Experience Edge.
4. Локально: `cd industry-verticals/travel && cp .env.remote.example .env.local && npm install && npm run dev`. Переменные из Deploy → Developer settings: `SITECORE_EDGE_CONTEXT_ID`, `NEXT_PUBLIC_SITECORE_EDGE_CONTEXT_ID`, `SITECORE_EDITING_SECRET`, `NEXT_PUBLIC_DEFAULT_SITE_NAME=skywings`, `NEXT_PUBLIC_DEFAULT_LANGUAGE=en`. Для проверки CDP/персонализации — `npm run build && npm run next:start`.
5. Vercel: Root Directory `industry-verticals/travel`, Node 22, Live context ID, `NEXT_PUBLIC_BASE_URL`, `NEXT_PUBLIC_PERSONALIZE_SCOPE` (если есть `PAGES_PERSONALIZE_SCOPE`), `PERSONALIZE_MIDDLEWARE_CDP_TIMEOUT=1000`, `PERSONALIZE_MIDDLEWARE_EDGE_TIMEOUT=1000`. Указать hostname сайта в SitecoreAI.
6. Sitecore Search пропустить (source 1197636 из README — аккаунт Sitecore); не заходить на `/search`.
7. Smoke-test: cookie Cloud SDK + запросы к `edge-platform.sitecorecloud.io`; гость с VIEW в CDP → Guests; тестовый вариант hero в Page builder виден на Vercel.

## Сценарий демо (12–15 мин)
Экран: слева сайт, справа **Memory Inspector** (панель memory-сервиса, факты появляются в реальном времени: категория, источник, время). Персона «Анна, вылет из Дубая».
1. **Сайт, который ничего не знает** — аноним, стандартный hero, смотрит Бали/Мальдивы → VIEW в CDP. «CDP знает что, но не почему».
2. **Разговор с консультантом** — чат: «летом, я, муж, двое детей 5 и 8, муж вегетарианец, в прошлом году были на Бали, пересадки > 2 ч не выдержим» → факты: family 2+2, diet vegetarian, visited Bali 2025, layover < 2h, season summer.
3. **Сайт перестраивается** — семейное направление с прямым рейсом из DXB, Бали убран, отели с kids club и вегетарианским меню, блок «Почему мы это предлагаем». Затем CDP-профиль с полями `memory_*` (guest data extension) и вариант в Page builder по audience `memory_travelParty = family`.
4. **Жизнь меняется (главный вау)** — «детей оставляем у бабушки, едем вдвоём на годовщину» → факт заменяется (supersede), сайт переключается на romantic adults-only.
5. **Другое устройство + «забудь меня»** — логин на телефоне (IDENTITY склеивает профиль) → память на месте; «забудь, что муж вегетарианец» → факт удалён из памяти и CDP.
6. **Агент для маркетолога** — Claude/Cursor + Marketer MCP (`https://marketer.sitecorecloud.io/mcp/marketer-mcp-prod`): «по агрегатам памяти создай персонализацию главной под крупнейший новый сегмент» → вариант hero появляется в Page builder.
Бонус: split-screen — две памяти, одна страница, два разных сайта.
Страховка: reset-скрипт (очистка памяти и CDP-гостя), предзаписанное видео каждого акта, удалить созданный агентом вариант после демо.

## Архитектура интеграции памяти (точки встраивания)
1. **Next.js middleware/proxy** — по cookie гостя / ID пользователя читать факты из memory API, передавать серверным компонентам.
2. **CDP guest data extensions** (`/v2.1/guests/{guestRef}/extensions/...`) — ключи `memory_*`, доступны в audience-условиях и decision models.
3. **Personalize decision model → Data Systems connection** — Personalize сам запрашивает memory-сервис (нельзя использовать `${guest.*}` в URL/headers/body connection).
4. **Triggered experience / webhook** — событие (напр. ORDER_CHECKOUT) → факт в память.
События CDP: VIEW (авто), IDENTITY, ADD, CONFIRM, CHECKOUT/ORDER_CHECKOUT, кастомные (`MEMORY_FACT_LEARNED`).
Позиционирование: CDP хранит поведенческие события и атрибуты, память — семантические факты из диалога; демо показывает их склейку.

## Актуальное по платформе (2025–2026)
- XM Cloud → SitecoreAI (Symposium 2025); CDP, Personalize, Search, Stream в одной платформе.
- Content SDK заменил JSS; Content SDK 2.0 (март 2026): `initContentSdk`, пакеты events/personalize/analytics-core, `middleware.ts` → `proxy.ts`, cookie `sc_cid`.
- Marketer MCP + Agent API поддерживают персонализацию и A/B/n (changelog 15.06.2026).
- Agentic Studio (20+ готовых агентов), Personalization insights dashboard (окт. 2026).

## Следующие шаги
1. Развернуть Skywings по runbook, пройти smoke-test.
2. Изменения контента: время перелёта из DXB, `DirectFlights`, поля отелей (familyFriendly, adultsOnly, vegetarianFriendly, kidsClub), при необходимости 8–10 направлений (Мальдивы и др.).
3. Код: чат-виджет консультанта, Memory Inspector, связка memory API ↔ CDP data extensions, ранжирование направлений/отелей по фактам, блок «Почему мы это предлагаем», IDENTITY при логине.
4. Персонализация в Page builder по `memory_*`, сценарий с Marketer MCP, reset-скрипт, запись видео-фоллбэков.
