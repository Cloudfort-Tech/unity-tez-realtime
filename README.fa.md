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
Assets/
├── TezSDK/
│   ├── Runtime/                  # خود SDK (اسمبلی: TezSDK.Runtime)
│   │   ├── TezClient.cs          # ماشین‌حالت اتصال + APIهای ارسال
│   │   ├── TezManager.cs         # بوت‌استرپ MonoBehaviour، پمپ client در هر فریم
│   │   ├── TezClientConfig.cs    # host/port، اتاق، گزینه‌های tick
│   │   ├── TezEventArgs.cs       # payload رویدادها (ورود/خروج peer، چت، سفارشی…)
│   │   ├── TezLocalPredictor.cs  # client-side prediction
│   │   ├── TezWorldMirror.cs     # mirror هماهنگ‌شده با state سرور
│   │   ├── TezTokenMinter.cs     # توکن دست‌دهی HMAC — فقط برای توسعه
│   │   ├── Protocol/             # TezCodec، TezMessage، TezWire، TezAckTracker
│   │   ├── Transports/           # ITezTransport + TezUdpTransport
│   │   ├── Components/           # TezNetworkObject / Transform / Spawner، ITezMoveInput
│   │   └── Channels/             # TezChannelsClient / Manager / Config / EventArgs
│   └── Tests/Editor/             # تست‌های انطباق codec
├── TezSamples/                   # scene و اسکریپت‌های نمونه (بخش نمونه‌ها)
└── Settings/                     # رندرر URP 2D، اکشن‌های InputSystem، Build Profileها
```

پلاگین native شخص ثالث وجود ندارد؛ SDK فقط از `UnityEngine`،
`System.Net.Sockets` (برای UDP) و `System.Net.WebSockets` (برای Channels)
استفاده می‌کند.

## شروع سریع

1. پروژه را با **Unity 6000.5.8f1** باز کنید (پروفایل‌های بیلد Android، Windows
   و Web در `Assets/Settings/Build Profiles` آماده‌اند).
2. یک `TezManager` در scene اولیه بگذارید. پیش‌فرض Inspector: هاست
   `127.0.0.1` و پورت `9000` — برای بازی زنده آن‌ها را به
   `tez.cloudfort.ir` (یا `tez-server` خودتان) تغییر دهید.
3. از جریان بازی متصل شوید و وارد اتاق شوید:

```csharp
var client = TezManager.Instance.Client;
await client.ConnectAsync();
client.JoinRoom("arena-1");
```

4. حرکت هر فریم را به‌صورت input بفرستید و رویدادهای یک‌باره را به‌صورت
   action یا پیام سفارشی:

```csharp
client.SendInput(moveDir, facing);      // هر فریم، unreliable
client.SendAction("jump");              // reliable، با ack
client.SendChat("gg");                  // متن reliable
client.SendCustom(myWireBytes);         // payload دلخواه خودتان
```

5. به prefab بازیکن `TezNetworkObject` + `TezNetworkTransform` و به scene یک
   `TezNetworkSpawner` اضافه کنید؛ peerهای راه‌دور خودکار ساخته و interpolate
   می‌شوند.

سریع‌ترین راه دیدن همهٔ این‌ها، اجرای sceneهای Beginner پایین است.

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

پوشهٔ `Assets/TezSDK/Runtime/Channels` یک کلاینت WebSocket pub/sub مستقل است —
نه به اتصال UDP نیاز دارد و نه به ورود به اتاق، پس چت و presence می‌تواند همان
وقت که هیچ match وجود ندارد در منوها هم کار کند.

- شکل endpoint: `wss://tez.cloudfort.ir/v1/channels/ws?key=<game-key>`
- `TezChannelsManager` بوت‌استرپ MonoBehaviour است؛ `TezChannelsClient` سوکت را
  مدیریت می‌کند و با backoff خودکار reconnect می‌کند.
- با نام کانال subscribe/publish کنید؛ رویدادهای ورودی از طریق
  `TezChannelsEventArgs` بیرون می‌آیند (پیام، تغییر presence، وضعیت اتصال).

Channels آخرین فیچر بزرگ اضافه‌شده به SDK است (بخش
[تغییرات اخیر](#تغییرات-اخیر)).

## احراز هویت و توکن‌ها

دست‌دهی UDP یک توکن کوتاه HMAC-SHA256 با چیدمان ۴۸ بایتی حمل می‌کند که با
Authenticator راستِ `tez-server` یکی است.

- `TezTokenMinter` این توکن‌ها را محلی محاسبه می‌کند — **فقط برای توسعه**، چون
  secret را داخل کلاینت می‌گذارد.
- در production سرورِ خودِ بازی توکن را در login می‌سازد و کلاینت فقط نتیجه را
  می‌گیرد. هرگز build منتشرشده با `TezTokenMinter` متصل به credential زنده
  نسازید.

## نمونه‌ها

همه زیر `Assets/TezSamples`، هر کدام با README خودش:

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

- **Editor**: هر نمونه scene را باز کنید و با Play به `tez-server` محلی یا
  هاست‌شده وصل شوید.
- **Android**: پکیج `ir.cloudfort.tez`، IL2CPP، minSdk 28، targetSdk 36؛ در
  Build Settings پروفایل Android را انتخاب کنید.
- **Windows / Web**: پروفایل بیلد موجود است؛ مقصد Web با خروجی
  IL2CPP+WASM در `Data/Plugins` اعتبارسنجی شده.
- Defineهای اسکریپتینگ استفاده‌شده: `SENTIS_ANALYTICS_ENABLED`،
  `APP_UI_EDITOR_ONLY`.

بستهٔ `com.unity.purchasing` در manifest است ولی هیچ کجا استفاده نمی‌شود —
میراث template است، نه وابستگی SDK.

## تست‌ها

تست‌های انطباق codec در `Assets/TezSDK/Tests/Editor` هستند. از Window →
General → Test Runner → Edit Mode داخل Unity اجراشان کنید. framing
`TezCodec`/`TezWire` را در برابر چیدمان بایتی known-good می‌سنجند، پس تغییر
پروتکل پیش از سیم، اول همان‌جا می‌شکند.

## تغییرات اخیر

- **سرویس Channels (تازه‌ترین، مهر ۱۴۰۵ / اکتبر ۲۰۲۶)**:
  `Runtime/Channels/*` — pub/sub روی WebSocket با reconnect خودکار و backoff،
  config/manager/events مستقل و نمونهٔ ChatAndEvents.
  - `TezClient` / `TezEventArgs` و config برای payloadهای مناسب کانال‌ها
    گسترش یافتند.
- اصلاحات `TezNetworkTransform` برای interpolation روان‌تر peerهای راه‌دور.
- پروفایل بیلد Web + پاس اعتبارسنجی WASM.

## نکات امنیتی

- secret زندهٔ دست‌دهی را سمت سرور نگه دارید؛ minter محلی فقط برای توسعه است.
- توکن کامل یا game key را لاگ نکنید؛ در گزارش باگ و لاگ دستگاه redact کنید.
