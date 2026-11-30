# نتیجه‌ی تست ریموت
- تاریخ و ساعت: 2026-11-30 17:58 UTC (21:28 +03:30)
- میزبان (OS / نسخه): Microsoft Windows 11 Pro (Build 26300, 64-bit) — منطقه‌ی زمانی میزبان UTC، تنظیمات منطقه‌ای ویندوز `fa-IR`
- مقصد (OS / VM یا فیزیکی / IP آخرین بخش مخفی شود مثل 192.168.1.xxx): Microsoft Windows 11 Pro (Build 22000) / فیزیکی (Dell Inspiron 5570) / `192.168.1.xxx`
- کامیت تست‌شده (`git rev-parse --short HEAD`): `858720b`

## نتیجه‌ی بیلد و تست‌های 🟢 (۱ تا ۷)

- `dotnet build RemoteWinDoctor` (وب): موفق (0 warning, 0 error)
- `dotnet build RemoteWinDoctor.Desktop` (دسکتاپ): موفق (2 warning در `MainWindow.xaml.cs:83`, 0 error)
- نکته درباره‌ی تست‌های ۱ و ۲: مسیر وب (`POST /api/diagnose-cim` روی `http://localhost:5055`) به‌طور پیش‌فرض با فرهنگ `fa-IR` میزبان اجرا شد؛ همچنین همان `CimDiagnosticCollector.Collect` با `CultureInfo.InvariantCulture` (مشابه مسیر `App.xaml.cs` در دسکتاپ) به‌صورت مجزا تست شد و مقایسه با `POST /api/diagnose` (PowerShell) نیز انجام گرفت.

| # | تست | نتیجه (PASS/FAIL/FALLBACK/SKIPPED) | خروجی یا خطای واقعی (کوتاه) | نکته |
|---|---|---|---|---|
| 1 | تشخیص عمیق ریموت | FAIL (وب) / PASS (دسکتاپ `InvariantCulture`) | وب (`3.08s`): `"Collector":"cim"`، مدل `Inspiron 5570`، CPU `i3-8130U`، RAM `16 GB Dual/Multi-Channel`، ولی `LastBoot="1405-09-08 15:14"` و `Score=100` (بدون خطاها). دسکتاپ (`1.73s`): `LastBoot="2026-11-29 15:14"` و `Score=85` (هم‌خوان با `POST /api/diagnose` در `9.69s`) | باگ فرهنگ `fa-IR` در `Program.cs` و `CimDiagnosticCollector.cs` (جزئیات در بخش ایرادهای کد) |
| 2 | `RecentErrors` ریموت | FAIL (وب) / PASS (دسکتاپ `InvariantCulture`) | وب: `RecentErrors: []` (۰ مورد). دسکتاپ (`InvariantCulture`): ۵ رویداد `Server` (`Id=2505`) مشابه خروجی PowerShell (`/api/diagnose`) | WMI کوئری تاریخ شمسی `14050908...` را با خطای `0x8033801a` رد می‌کند و `Q()` استثنا را قورت می‌دهد؛ ساعت‌های `ToLocalTime()` به تایم‌زون میزبان (UTC) تبدیل می‌شوند |
| 3 | اسنپ‌شات (`SnapshotHelper.TakeNative`) | PASS | `1.86s`: `SysMain=Stopped/Disabled`، `PowerPlan=High performance`، `FastStartup=False`، `UpdateCacheMB=0.1`، `TempMB=173.9`، `CFreeGB=107.4`، `PendingReboot=False`، `StartupCount=20` | هر دو مسیر CIM و `C$` روی ریموت بدون خطا کار کردند |
| 4 | مانیتور زنده (`LiveMonitorHelper.StartNative`) | PASS | `7.55s` برای دریافت ۳ نمونه: `cpu=15/12/12`، `ram=41.8`، `disk=1`، فهرست ۳ پروسه‌ی `top`؛ `Errors=0` و `CleanExit=True` پس از `Dispose()` | قطع اتصال بدون خطا و سریع |
| 5 | Windows Repairs (اسکن) (`WindowsRepairNative.Scan`) | PASS | `9.91s`: هر ۸ خط `RWC|...` (`assoc`, `iconcache`, `policies`, `ifeo`, `proxy`, `cdfilters`, `wu`, `defender`) تولید شد | بدون لاین خطا یا fallback |
| 6 | Toolbox (۶A–۶D) | FAIL (جزئی: 6A/6B/6C PASS، 6D Timeout) | `ResourceSnapshot` (`1.17s`)؛ `Battery` (`0.11s`، `Wear: 97.3%`)؛ `RecentErrors` (`55.80s`، ۱۰ خطای System + ۵ Application)؛ `LargestFiles`: پس از `8m50s+` روی `\\ip\C$` تمام نشد و متوقف شد | `RecentErrors` در این ابزار ~۵۶ ثانیه طول کشید؛ `LargestFiles` روی SMB وای‌فای بسیار کند است و timeout ندارد |
| 7 | Startup Manager (لیست) (`ToolboxNative.StartupEntries`) | PASS | `15.61s`: ۲۰ ورودی استارتاپ (مطابق `StartupCount=20` در تست ۳) با وضعیت `Enabled` و اطلاعات `Publisher/Desc` از طریق `C$` | همان‌طور که در بند ۵ راهنما آمده، ستون `Scope` برای ورودی‌های کاربر به‌جای نام کاربر، SID را نمایش می‌دهد |
| 8 | Startup Manager (toggle) 🟡 | SKIPPED | — | نیاز به تایید صریح کاربر و VM اسنپ‌شات‌دار |
| 9 | Fix: Fast Startup 🟡 | SKIPPED | — | نیاز به تایید صریح کاربر و VM اسنپ‌شات‌دار |
| 10 | DNS 🟡 | SKIPPED | — | نیاز به تایید صریح کاربر و VM اسنپ‌شات‌دار |
| 11 | Windows Repairs: Proxy/WU 🟡 | SKIPPED | — | نیاز به تایید صریح کاربر و VM اسنپ‌شات‌دار |
| 12 | بهینه‌ساز 🔴 | SKIPPED | — | نیاز به تایید صریح کاربر و VM اسنپ‌شات‌دار |
| 13 | Free up space 🔴 | SKIPPED | — | نیاز به تایید صریح کاربر و VM اسنپ‌شات‌دار |

خروجی‌های متنی خلاصه‌شده و پاک‌سازی‌شده (بدون رمز، نام کاربری، و IP کامل) در [test-results/remote-tests-858720b.txt](test-results/remote-tests-858720b.txt) ذخیره شده‌اند.

## ایرادهای کد (اختیاری)
- `RemoteWinDoctor/Program.cs:1-17` و `RemoteWinDoctor/Services/CimDiagnosticCollector.cs:199,285,302` و `RemoteWinDoctor/Services/SnapshotHelper.cs:83` — در پروژه‌ی وب (برخلاف `RemoteWinDoctor.Desktop/App.xaml.cs:263-264`) `CultureInfo.InvariantCulture` تنظیم نشده است. روی ویندوز `fa-IR`، متد `DateTime.UtcNow.AddHours(-24).ToString("yyyyMMddHHmmss")` تاریخ شمسی (`14050908...`) می‌سازد و کوئری WQL روی `Win32_NTLogEvent` با خطای `HRESULT 0x8033801a` (`The WQL query is invalid`) شکست می‌خورد، و سپس `Q()` در خط `302` استثنای `CimException` را بدون گزارش قورت می‌دهد؛ در نتیجه `RecentErrors` خالی و `Health.Score` به‌اشتباه `100` (به‌جای `85`) برمی‌گردد. همچنین `LastBoot` به شمسی (`1405-09-08 15:14`) برمی‌گردد. **پیشنهاد:** تنظیم `CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture` در `Program.cs` و پاس‌دادن صریح `CultureInfo.InvariantCulture` به همه‌ی `.ToString(...)`های تاریخ در `CimDiagnosticCollector.cs` و `SnapshotHelper.cs`.
- `RemoteWinDoctor/Services/ToolboxNative.cs:107-146` و `RemoteWinDoctor.Desktop/MainWindow.xaml.cs:2109` — پیمایش کل `C$` (از جمله `ProgramData` و `AppData`) از روی SMB به‌صورت تک‌رشته‌ای، همراه با فراخوانی اضافه‌ی `new FileInfo(f).Length` پس از `Directory.EnumerateFiles(dir)` باعث شد `LargestFiles` بیش از ~۹ دقیقه طول بکشد و به پایان نرسد؛ ضمن اینکه `RunToolboxTool` در مسیر Native هیچ `CancellationToken` یا timeout ندارد (برخلاف مسیر PowerShell با `timeoutSeconds: 60`). **پیشنهاد:** استفاده از `new DirectoryInfo(dir).EnumerateFiles()` برای حذف درخواست SMB اضافی روی هر فایل، و برای ماشین ریموت یا اضافه‌کردن timeout/لغو و یا بازگرداندن `null` جهت اجرای سریع روی دیسک محلی مقصد با PowerShell.
- `RemoteWinDoctor/Services/ToolboxNative.cs:52` — عبارت `100 - wear` گرد نشده است و در خروجی مقدار `Battery Health: 2.700000000000003%` نمایش داده شد. **پیشنهاد:** استفاده از `Math.Round(100 - wear, 1)`.
- `RemoteWinDoctor/Services/ToolboxNative.cs:67-105` — کوئری `Win32_NTLogEvent` بدون فیلتر زمانی یا محدودیت سمت سرور در `ToolboxNative.RecentErrors` روی مقصد ریموت `55.80s` زمان برد (در حالی که `CimSessionFactory` روی `30s` تایم‌اوت می‌گذارد؛ شانس آوردیم هر کوئری زیر ۳۰ ثانیه تمام شد). **پیشنهاد:** افزودن فیلتر `TimeGenerated > ...` (با `InvariantCulture`) یا محدودیت منطقی تا در لاگ‌های شلوغ به تایم‌اوت ۳۰ ثانیه نخورد.
- `RemoteWinDoctor/Services/NativeTarget.cs:103` — کوئری `SELECT AccountName, ReferencedDomainName FROM Win32_SID WHERE SID = '...'` در CIM ریموت خروجی نمی‌دهد و باعث نمایش SID خام در Startup Manager می‌شود. **پیشنهاد:** کوئری `Win32_Account` یا خواندن نام پوشه‌ی `ProfileImagePath` به‌عنوان fallback.
- `RemoteWinDoctor/Services/CimDiagnosticCollector.cs:291` و `RemoteWinDoctor/Services/ToolboxNative.cs:100` — فراخوانی `.ToLocalTime()` زمان رویدادهای مقصد را به تایم‌زون سیستم **میزبان** تبدیل می‌کند (مثلاً `17:37:19` UTC میزبان به‌جای `21:07:19` ساعت مقصد). **پیشنهاد:** در نظر گرفتن تایم‌زون مقصد یا شفاف‌سازی برچسب زمانی در خروجی.
- `RemoteWinDoctor.Desktop/MainWindow.xaml.cs:83` — ۲ هشدار کامپایل `CS8601` روی `_navLabels[nav] = nav.Content;`. **پیشنهاد:** استفاده از `nav.Content ?? ""`.
