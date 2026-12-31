# Tez — SDK بازی چندنفره Realtime برای Unity (راهنمای فارسی)

Tez کلاینت سرویس realtime کلادفورت برای Unity است و دو قابلیت مستقل به بازی
می‌دهد:

1. **همگام‌سازی اتاق روی UDP** — رد و بدل کردن state با تأخیر کم برای تعداد
   کم بازیکن (حرکت، جهت، اکشن، چت، پیام دلخواه) با interpolation، mirror از
   state سرور، و انتخابی‌بودن client-side prediction.
2. **Channels روی WebSocket** — یک سرویس pub/sub برای چت، حضور (presence) و
   رویدادهای لابی که مستقل از اتصال UDP و بدون ورود به اتاق هم کار می‌کند.

سمت سرور، پروژه `tez-server` (راست) در `tez.cloudfort.ir` است. این ریپازیتوری
فقط شامل SDK یونیتی و نمونه‌های اجرایی آن است.

## فهرست

- [ساختار این پروژه](#ساختار-این-پروژه)
- [نصب](#نصب)
- [شروع سریع](#شروع-سریع)
- [مفاهیم پایه](#مفاهیم-پایه)
- [Channels](#channels)
- [احراز هویت و توکن‌ها](#احراز-هویت-و-توکنها)
- [نمونه‌ها](#نمونهها)
- [بیلد و اجرا](#بیلد-و-اجرا)
- [تست‌ها](#تستها)
- [تغییرات اخیر](#تغییرات-اخیر)

## ساختار این پروژه

```
(ریشهٔ ریپو یک پکیج UPM به نام com.tez.client است)
package.json
Runtime/                      # خود SDK (اسمبلی: TezSDK.Runtime)
├── TezClient.cs              # ماشین‌حالت اتصال + APIهای ارسال
├── TezManager.cs             # بوت‌استرپ MonoBehaviour، پمپ client در هر فریم
├── TezClientConfig.cs        # host/port، پروتکل، اتاق، توکن
├── TezEventArgs.cs           # payload رویدادها (ورود/خروج peer، چت، سفارشی…)
├── TezLocalPredictor.cs      # client-side prediction
├── TezWorldMirror.cs         # mirror هماهنگ‌شده با state سرور
├── TezTokenMinter.cs         # توکن دست‌دهی HMAC — فقط برای توسعه
├── Protocol/                 # TezCodec، TezMessage، TezWire، TezAckTracker
├── Transports/               # ITezTransport + UDP + تونل WebSocket
├── Components/               # TezNetworkObject / Transform / Spawner، ITezMoveInput
└── Channels/                 # TezChannelsClient / Manager / Config / EventArgs
Tests/Editor/                 # تست‌های edit-mode
Tez-0.1.1.unitypackage        # SDK، تست‌ها و اسکریپت‌های نمونه برای نصب در Assets
```

پلاگین native شخص ثالث وجود ندارد؛ SDK فقط از `UnityEngine`،
`System.Net.Sockets` (برای UDP) و `System.Net.WebSockets` (برای Channels)
استفاده می‌کند.

## نصب

از Window → Package Manager → **+ → Add package from git URL**:

```
https://github.com/Cloudfort-Tech/unity-tez-realtime.git#v0.1.1
```

یا پکیج UPM را نصب کنید یا فایل `.unitypackage` را، نه هر دو؛ محتوایشان یکی است.

**WebGL** همیشه از مسیر WebSocket وصل می‌شود، چون مرورگر UDP ندارد. **Ws Url** را
روی پل خودتان بگذارید؛ `Host` و `Port` استفاده نمی‌شوند. Channels هم کار می‌کند.

- صفحه‌ای که با `https://` باز شده فقط به آدرس `wss://` وصل می‌شود.
- سرور `BroadcastingAuthUrl` باید origin صفحه را مجاز کند (CORS).
- مرورگر تب پنهان را متوقف می‌کند و موتور کلاینتی را که ۱۰ ثانیه ساکت باشد حذف
  می‌کند. رویداد `Disconnected` را مدیریت کنید، مثلاً با صدا زدن
  `TezManager.Instance.Connect()` وقتی تب دوباره دیده شد.
- بدون `TezManager`، در هر فریم `client.Pump()` را صدا بزنید؛ در WebGL کار شبکه هم
  همان‌جا انجام می‌شود.

روی شبکه‌هایی که UDP بسته است، در `TezManager` مقدار **Protocol** را `WebSocket`
بگذارید.

## شروع سریع

1. پکیج را در پروژه‌ای با Unity 2021.3 یا جدیدتر نصب کنید.
2. یک `TezManager` در scene اولیه بگذارید. پیش‌فرض Inspector: هاست
   `127.0.0.1` و پورت `9000` — برای بازی زنده آن‌ها را به
   `tez.cloudfort.ir` (یا `tez-server` خودتان) تغییر دهید.
3. از جریان بازی متصل شوید و وارد اتاق شوید:

```csharp
var client = TezManager.Instance.Client;   // خود TezManager در Start می‌سازد
client.JoinSucceeded += e => Debug.Log($"joined {e.RoomName}");
client.JoinFailed += e => Debug.Log($"could not join {e.RoomName}"); // پر یا در دسترس نبودن

if (client.State == TezClientState.Connected) client.JoinRoom("arena-1");
else client.Connected += _ => client.JoinRoom("arena-1");
```

   اگر فقط یک اتاق دارید، **Auto Join Room** را در `TezManager` پر کنید. برای
   اتصال دستی، **Connect On Start** را خاموش کنید و
   `TezManager.Instance.Connect()` را صدا بزنید.

4. حرکت هر فریم را به‌صورت input بفرستید و رویدادهای یک‌باره را به‌صورت
   action یا پیام سفارشی:

```csharp
client.SendInput(moveDir, facing);                  // با نرخ ثابت، unreliable
client.SendAction(kind: 1, target: 0);              // reliable؛ target صفر یعنی کل اتاق
client.SendChat("gg");                              // متن reliable
client.SendCustom(7, bytes, bytes.Length);          // payload دلخواه، تا حدود ۱۱۸۰ بایت
client.SendData(new Dictionary<string, object> { ["hp"] = 80 }); // JSON، سازگار با SDK جاوااسکریپت
```

5. به prefab بازیکن `TezNetworkObject` + `TezNetworkTransform` و به scene یک
   `TezNetworkSpawner` اضافه کنید؛ peerهای راه‌دور خودکار ساخته و interpolate
   می‌شوند.

اسکریپت‌های نمونهٔ پایین همهٔ این‌ها را در عمل نشان می‌دهند.

## مفاهیم پایه

**قاعده تک‌state Tez.** هر peer دقیقاً یک state صفحه‌ای (موقعیت + جهت) دارد که
هر فریم استریمش می‌کند. بقیهٔ چیزها — پرش، شلیک، چت — پیام‌های گسسته روی همان
لایه‌اند. طراحی حول همین تک‌مرجعیت برای هر peer است که sync را ساده نگه
می‌دارد؛ README نمونه‌ها این را باز می‌کند.

**ماشین‌حالت client.** `TezClient` مراحل `Idle → Connecting → Connected →
JoinedRoom` را طی می‌کند و برای ورود/خروج peer و پیام‌های دریافتی event می‌زند.
`TezManager` هر فریم رندر یک‌بار پمپش می‌کند.

**Transport.** `TezUdpTransport` پیش‌فرض است (با فیکس مشکل نویز ICMP-reset در
Windows برای peerهای بسته‌شده). شکاف `ITezTransport` گذاشته شده تا transport
دیگر قابل جاگذاری باشد.

**Reliability.** قطعات پروتکل: `TezCodec`/`TezWire` (framing)،
`TezAckTracker` (ack پیام‌های reliable)، `TezWorldMirror` +
`TezLocalPredictor` (هماهنگ prediction محلی با view سرور).

## Channels

پوشهٔ `Runtime/Channels` یک کلاینت WebSocket pub/sub مستقل است —
نه به اتصال UDP نیاز دارد و نه به ورود به اتاق، پس چت و presence می‌تواند همان
وقت که هیچ match وجود ندارد در منوها هم کار کند.

- شکل endpoint: `wss://tez.cloudfort.ir/v1/channels/ws?key=<game-key>`
- `TezChannelsManager` بوت‌استرپ MonoBehaviour است؛ `TezChannelsClient` سوکت را
  مدیریت می‌کند، با backoff خودکار reconnect می‌کند و دوباره عضو همان کانال‌ها
  می‌شود. `Subscribe` را قبل از برقرار شدن اتصال هم می‌شود صدا زد.
- کلاینت فقط subscribe می‌کند و publish کار بک‌اند شماست. پیام‌ها از
  `EventReceived` / `OnEvent`، presence از `PresenceChanged` و وضعیت اتصال از
  `Connected` / `Disconnected` می‌آیند.

Channels آخرین فیچر بزرگ اضافه‌شده به SDK است (بخش
[تغییرات اخیر](#تغییرات-اخیر)).

## احراز هویت و توکن‌ها

دست‌دهی UDP یک توکن کوتاه HMAC-SHA256 با چیدمان ۴۸ بایتی حمل می‌کند که با
Authenticator راستِ `tez-server` یکی است.

- `TezTokenMinter` این توکن‌ها را محلی محاسبه می‌کند — **فقط برای توسعه**، چون
  secret را داخل کلاینت می‌گذارد.
- در production سرورِ خودِ بازی توکن را در login می‌سازد و کلاینت فقط نتیجه را
  می‌گیرد: قبل از اتصال `TezManager.Token` (یا `TezClientConfig.Token`) را مقدار
  بدهید. هرگز build منتشرشده با `TezTokenMinter` متصل به credential زنده
  نسازید.

## نمونه‌ها

اسکریپت‌های نمونه داخل `Tez-0.1.1.unitypackage` هستند و در
`Assets/TezSamples/Common` قرار می‌گیرند. خود sceneها در این ریپو نیستند:

| Scene | چه چیزی یاد می‌دهد |
| --- | --- |
| `Beginner/ConnectAndMove` | اتصال، ورود به اتاق، دیدن حرکت peer راه‌دور |
| `Beginner/SyncObject` | `TezNetworkObject`/`TezNetworkTransform` و spawning |
| `Beginner/ChatAndEvents` | چت، اکشن، پیام سفارشی، Channels |
| `Advanced/Arena` | آرینای دولایهٔ کامل: جوی‌استیک لمسی، ویژوال، دکور |

اسکریپت‌هایی که ارزش کپی کردن دارند: `TezMultiPlatformMove.cs` (کیبورد + استیک
لمسی از طریق `ITezMoveInput`)، `TezMobileUI.cs`، `TezChatSample.cs`،
`TezActionSample.cs`، `TezCustomSample.cs`، `TezGateProbe.cs` (عیب‌یابی
NAT/gate)، `TezPlayerVisuals.cs`.

## بیلد و اجرا

- **Editor**: با Play به `tez-server` محلی یا هاست‌شده وصل شوید.
- **دسکتاپ، Android و iOS**: با Mono یا IL2CPP، بدون تنظیم اضافه.
- **WebGL**: از طریق پل کار می‌کند؛ توضیح بالا را ببینید.

## تست‌ها

تست‌ها در `Tests/Editor` هستند. به `Packages/manifest.json` پروژه‌تان
`"testables": ["com.tez.client"]` اضافه کنید و از Window → General → Test Runner →
Edit Mode اجراشان کنید. رفتار ارسال و دریافت کلاینت و framing
`TezCodec`/`TezWire` را در برابر چیدمان بایتی known-good می‌سنجند، پس تغییر
پروتکل پیش از سیم، اول همان‌جا می‌شکند.

## تغییرات اخیر

- **v0.1.1**: فایل‌های `.meta` اضافه شد (بدون آن‌ها Unity کل پکیج UPM را نادیده
  می‌گرفت)؛ پیام‌های reliable تا رسیدن ack دوباره ارسال می‌شوند و تکراری تحویل
  نمی‌شوند؛ شکست در تعویض اتاق شما را در اتاق قبلی نگه می‌دارد؛ `SendData` JSON
  معتبر می‌سازد؛ Channels بعد از reconnect دوباره عضو کانال‌ها می‌شود؛
  `TezManager.Token` و پشتیبانی WebGL از طریق پل اضافه شد.
- **سرویس Channels (تازه‌ترین، مهر ۱۴۰۵ / اکتبر ۲۰۲۶)**:
  `Runtime/Channels/*` — pub/sub روی WebSocket با reconnect خودکار و backoff،
  config/manager/events مستقل و نمونهٔ ChatAndEvents.
  - `TezClient` / `TezEventArgs` و config برای payloadهای مناسب کانال‌ها
    گسترش یافتند.
- اصلاحات `TezNetworkTransform` برای interpolation روان‌تر peerهای راه‌دور.

## نکات امنیتی

- secret زندهٔ دست‌دهی را سمت سرور نگه دارید؛ minter محلی فقط برای توسعه است.
- توکن کامل یا game key را لاگ نکنید؛ در گزارش باگ و لاگ دستگاه redact کنید.
