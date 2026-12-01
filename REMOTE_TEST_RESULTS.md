# نتیجه‌ی تست ریموت (مقصد clean)

- **وضعیت اولیه‌ی مقصد:** **`clean`** (ویندوز ۱۰ پرو دست‌نخورده؛ هرگز پیش از این تست، WinRM روی آن راه‌اندازی نشده بود)
- تاریخ و ساعت: 2026-12-01 13:53 UTC (17:23 +03:30)
- میزبان (OS / نسخه): Microsoft Windows 11 Pro (Build 26300, 64-bit، تایم‌زون UTC، لوکیل `fa-IR`، وضعیت WinRM از قبل `pre-configured` و `TrustedHosts = *`)
- مقصد (OS / VM یا فیزیکی / IP آخرین بخش مخفی شود مثل 192.168.1.xxx): Microsoft Windows 10 Pro (`10.0.19044 Build 19044`) / فیزیکی (Acer TravelMate 5760G) / `192.168.1.xxx`
- کامیت تست‌شده (`git rev-parse --short HEAD`): `b22f5ff`
- بیلد پورتابل استفاده‌شده: `Portable/RemoteWinDoctor.Desktop.exe` (`65,198,388` بایت، ساخته‌شده از همین شاخه در `b22f5ff`) و پروژه‌ی وب `RemoteWinDoctor` (`0 error`)

---

## وضعیت پایه پیش از اجرای `.bat` (بخش ۲.۱)

**روی مقصد (اجراشده توسط کاربر پیش از `.bat`):**
- `sc query WinRM`: `STATE : 1  STOPPED` (`WIN32_EXIT_CODE : 1077`)
- `winrm enumerate winrm/config/listener`: خطای `WSManFault -2144108526 (0x80338012)` (سرویس متوقف)
- `netsh advfirewall firewall show rule name=all | findstr /i "5985 WinRM"`: فقط دو ردیف `LocalPort: 5985` پیش‌فرض (بدون قانون `RemoteWinDoctor WinRM`)
- `reg query HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v LocalAccountTokenFilterPolicy`: `ERROR: The system was unable to find the specified registry key or value.`

**بررسی از سمت میزبان پیش از `.bat` (به‌علت بسته‌بودن کامل کانال ریموت، دسترسی مستقیم وجود نداشت):**
- `arp -a`: مقصد در جدول ARP دیده شد (`dynamic`)
- Ping: `TimedOut` (`False`)؛ پورت‌های TCP `5985`, `5986`, `445`, `135`, `3389`, `22`: همگی `False`
- `Test-WSMan`: `WSManFault Code="2150859046"`
- `sc \\192.168.1.xxx query WinRM`: `[SC] OpenSCManager FAILED 1722: The RPC server is unavailable.`
- `reg query \\192.168.1.xxx\...`: `ERROR: The network path was not found.`

---

## یافته‌های تست ۰ (راه‌اندازی مقصد `clean`)

| مرحله | وضعیت | خروجی و یافته‌های واقعی |
|---|---|---|
| اجرای `RemoteSetupTarget.bat` (دور اول پیش از `b22f5ff`) | ناقص برای ویندوز `clean` | پورت `5985` باز و `Test-WSMan` موفق شد، اما `Port 445` (`C$`) بسته ماند و هر دو حساب (`administrator` و ادمین محلی) با `Access is denied (0x80070005)` رد شدند. |
| بررسی وضعیت مقصد پس از `.bat` اولیه | علت‌ها مشخص شد | ۱) حساب داخلی `administrator` در ویندوز `clean` به‌طور پیش‌فرض غیرفعال بود (`Account active: No`) و رمز آن نیز نیاز به تنظیم داشت؛ ۲) حساب ادمین محلی دیگر (`<USER>`) عضو `Administrators` و فعال بود ولی `LocalAccountTokenFilterPolicy` وجود نداشت؛ ۳) شبکه‌ی `Wi-Fi` روی `Public` بود و قانون فایروال File and Printer Sharing (`FPS-SMB-In-TCP`, پورت `445`) خاموش بود (گرچه سرویس `LanmanServer` و اشتراک `C$` وجود داشت). |
| خطای قابل‌خواندن CIM در `4df61d0` | بهبود یافته ولی شرط جزئی خطا داشت | `POST /api/diagnose-cim` به‌جای `"Sequence contains no elements"` خطای `"Cannot read the remote PC over WinRM/CIM (Access is denied.)"` داد، ولی راهنمای بخش `else` نمایش داده شد (جزئیات در ایرادهای کد). |
| مراحل دستی اجراشده برای بازشدن دسترسی ریموت | تکمیل پیش‌نیازها | ۱) تغییر پروفایل شبکه از `Public` به `Private` (`Set-NetConnectionProfile`)؛ ۲) فعال‌کردن `administrator` و تنظیم رمز (`net user administrator /active:yes`) + ثبت `LocalAccountTokenFilterPolicy=1`؛ ۳) فعال‌کردن `FPS-SMB-In-TCP` (`Enable-NetFirewallRule -Name FPS-SMB-In-TCP`). پس از این‌ها هر دو حساب روی CIM (`5985`) و `C$` (`445`) متصل شدند. |

> **نکته‌ی مهم درباره تست ۰ و `RemoteSetupTarget.bat` (`b22f5ff`):**
> با وجود اضافه‌شدن `[Optional A]` و `[Optional B]` در `b22f5ff`، اگر شبکه‌ی مقصد روی `Public` باشد گزینه‌ی B پورت `445` را باز نمی‌کند (باید کاربر دستی شبکه را `Private` کند). همچنین روی ویندوز ۱۰/۱۱ تمیز، حساب داخلی `Administrator` معمولاً `Account active: No` است؛ بنابراین راهنما یا `.bat` باید واضح بگوید یا `LocalAccountTokenFilterPolicy=1` برای کاربر لاگین‌شده زده شود یا حساب `Administrator` فعال و رمزگذاری شود.

---

## نتیجه‌ی تست‌های 🟢 (۱ تا ۷) و تست تکمیلی

| # | تست | نتیجه (PASS/FAIL/FALLBACK/SKIPPED) | خروجی یا خطای واقعی (کوتاه) | نکته |
|---|---|---|---|---|
| 0 | آماده‌سازی مقصد `clean` | **FAIL (فقط با `.bat` اولیه) / PASS (پس از مراحل دستی فوق)** | پس از `.bat`: `5985` باز شد ولی `Access is denied` و بسته ماندن `445` مانع تست ۱ شد تا مراحل دستی بالا انجام شدند | هر مرحله‌ی دستی در جدول بالا جداگانه ثبت شده است |
| 1 | تشخیص عمیق ریموت | **PASS** | `POST /api/diagnose-cim` (`2.25s`): `"Collector":"cim"`، `Acer TravelMate 5760G`، `i5-2450M`، `4 GB Dual/Multi-Channel`، `Dahua C800 256GB SSD`، `GT 520M + HD 3000`، `LastBoot="2025-08-27 06:19"`، `Health.Score=75` | کاملاً هم‌ساختار با `POST /api/diagnose` (`9.20s`, `Score=75`)؛ اصلاح فرهنگ `fa-IR` در `f88b32d` مشکل تاریخ شمسی را حل کرد |
| 2 | `RecentErrors` ریموت | **PASS** | `[]` (۰ خطای Critical/Error در ۲۴ ساعت اخیر لاگ System)، مطابق دقیق خروجی PowerShell (`/api/diagnose`) | تایم‌اوت جدید `90s` و فیلتر `InvariantCulture` بدون خطا اجرا شدند |
| 3 | اسنپ‌شات (`SnapshotHelper.TakeNative`) | **PASS** | `1.34s`: `SysMain=Running/Automatic`، `PowerPlan=Balanced`، `FastStartup=True`، `UpdateCacheMB=979.1`، `TempMB=134.7`، `CFreeGB=57`، `PendingReboot=True`، `StartupCount=9` | هر دو مسیر CIM و `C$` روی ریموت بدون خطا کار کردند |
| 4 | مانیتور زنده (`LiveMonitorHelper.StartNative`) | **PASS** | `7.34s` برای ۳ نمونه: `cpu=3/2/0`، `ram=57.3/57.3/57.2`، `disk=1/4/1`، `top=[WmiPrvSE]`؛ `Errors=0`، `CleanExit=True` | توقف بدون خطا |
| 5 | Windows Repairs (اسکن) (`WindowsRepairNative.Scan`) | **PASS** | `3.13s`: هر ۸ خط `RWC|...` (`assoc`, `iconcache 9.2 MB`, `policies`, `ifeo`, `proxy`, `cdfilters`, `wu`, `defender`) تولید شد | بدون خطا یا fallback |
| 6 | Toolbox (۶A تا ۶D) | **PASS** | `ResourceSnapshot` (`1.35s`)؛ `Battery` (`0.16s`، `AS01D31`، `19.5%` / `Wear: 80.5%`)؛ `RecentErrors` (`1.09s`، یک خطای `winsat.exe` در Application با `Z`)؛ `LargestFiles` (`0.91s`، ۲۰ فایل بزرگ از `C$`) | همه‌ی اصلاحات `f88b32d` (`Math.Round` باتری، پنجره‌ی ۱۴روزه و برچسب UTC در `RecentErrors`، حذف `FileInfo` اضافه و skip پوشه‌های `ProgramData/AppData` در `LargestFiles`) عالی کار کردند |
| 7 | Startup Manager (لیست) (`ToolboxNative.StartupEntries`) | **PASS** | `2.13s`: ۷ ورودی استارتاپ با Publisher/Desc از `C$` و نام کاربر مقصد `<USER>` در ستون `Scope` | اصلاح `ProfileImagePath` در `f88b32d` نام کاربر را به‌درستی به‌جای SID نمایش داد |
| 4.2 | سلامت دیسک (SMART) — فقط‌خواندنی | **FALLBACK (PASS)** | `5.25s` از مسیر PowerShell Remoting: `Dahua C800 256GB SSD`, `Status: Good (ATA)`, `Power-on: 6 h`, `28 °C`, `Reallocated: 0` | مطابق انتظار بخش ۴.۲ برای ریموت از مسیر PowerShell اجرا شد |
| 8 | Startup Manager (toggle) 🟡 | **PASS** | `OneDrive` (در `HKEY_USERS\<SID>`) غیرفعال شد (`SetOk=True`, `Enabled=False`, `RegByte0=3`) و دوباره فعال شد (`SetOk=True`, `Enabled=True`, `RegByte0=2`) | تغییرات در رجیستری `StartupApproved` مقصد ذخیره و برگردانده شد |
| 9 | Fix: Fast Startup 🟡 | **PASS** | `IssueFixes.RunFixNative("fast-startup")` خروجی `RWD|ok|Fast Startup turned off|Takes effect from the next shutdown.` داد | اسنپ‌شات بعدی `FastStartup=False` و امتیاز سلامت از `75` به `80` ارتقا یافت |
| 10 | DNS 🟡 | **PASS** | کارت `Wi-Fi` (`Qualcomm Atheros AR5B97`): `DNS=192.168.1.1` → `set-dns-google` (`8.8.8.8, 8.8.4.4`) → `reset-dns-auto` (`192.168.1.1`) | هم از CIM و هم از `ipconfig /all` روی مقصد تغییر و بازگشت تایید شد (`DHCP=True`) |
| 11 | Windows Repairs: Proxy/WU 🟡 | **SKIPPED** | — | در اسکن #5 این دو مورد `ok` بودند (مشکلی برای رفع وجود نداشت) |
| 12 | بهینه‌ساز 🔴 | **SKIPPED** | — | فقط برای VM اسنپ‌شات‌دار با تایید صریح |
| 13 | Free up space 🔴 | **SKIPPED** | — | فقط برای VM اسنپ‌شات‌دار با تایید صریح |

### خلاصه‌ی سلامت و خطاهای پیداشده روی ویندوز مقصد
- **Device Manager (کد ۲۸ — نبود درایور):** `EgisTec_ES603` (سنسور اثر انگشت) و `PCI Device` (`VEN_10EC&DEV_5209` کارت‌خوان Realtek).
- **وضعیت بهینه‌سازی و سیستم:** رم کل `4 GB` (`3.86 GB` قابل‌استفاده)، `Fast Startup` در ابتدا روشن بود و در تست #۹ خاموش شد (امتیاز سلامت `75` → `80`)، `SysMain` در حال اجرا، پلن `Balanced`، `979.1 MB` فایل کش آپدیت و `134.7 MB` فایل موقت، `PendingReboot=True`، آخرین بوت ثبت‌شده `2025-08-27` (`UptimeHours=11071.5`)، باتری `80.5%` فرسوده (`19.5%` سلامت)، و یک خطای اخیر کرش `winsat.exe` در لاگ Application. وضعیت دیسک SSD سالم (`Good`, `28 °C`, ۶ ساعت کارکرد).

خروجی‌های پاک‌سازی‌شده (بدون رمز، نام کاربری حساس یا IP کامل) در [test-results/remote-tests-b22f5ff.txt](test-results/remote-tests-b22f5ff.txt) ذخیره شده‌اند.

---

## ایرادهای کد (اختیاری)
- `RemoteWinDoctor/Services/CimDiagnosticCollector.cs:32-34` — در تست پیش از تنظیم `LocalAccountTokenFilterPolicy`، خطای WSMan متن `"Access is denied."` داشت ولی `ex.NativeErrorCode == NativeErrorCode.AccessDenied` برقرار نشد؛ بنابراین راهنمای اشتباهِ شاخه‌ی `else` (`Check that RemoteSetupTarget.bat was run...`) به‌جای راهنمای `LocalAccountTokenFilterPolicy=1` نمایش داده شد. **پیشنهاد:** بررسی `ex.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)` یا کد خطای `0x80070005` در `ex.HResult` / `ex.StatusCode` علاوه بر `NativeErrorCode.AccessDenied`.
- `RemoteWinDoctor/Services/RemoteSetupHelper.cs:67-98` — در `RemoteSetupTarget.bat`: ۱) تمام خطاها با `>nul 2>&1` مخفی می‌شوند و وضعیت `[OK]`/`[ERR]` واقعی برای مراحل ۱ تا ۳ چاپ نمی‌شود؛ ۲) `[Optional B]` فقط روی `profile=private` عمل می‌کند در حالی که شبکه‌ی ویندوز تمیز اغلب `Public` است و کاربر بدون تغییر دستی شبکه متوجه بازنشدن پورت `445` نمی‌شود؛ ۳) در ویندوزهای تمیز حساب پیش‌فرض `Administrator` معمولاً غیرفعال (`Account active: No`) است. **پیشنهاد:** بررسی و نمایش خطای واقعی در صورت شکست مراحل، چک‌کردن وضعیت `Public`/`Private` (یا راهنمایی واضح در `.bat` برای Private کردن شبکه)، و یادآوری فعال‌بودن حساب یا اجرای `[Optional A]` برای کاربر ادمین محلی.
- `RemoteWinDoctor/Services/PowerShellExecutor.cs:88-89` — در اجرای ریموت `Invoke-Command`، دستور `[Console]::OutputEncoding = [System.Text.Encoding]::UTF8` داخل نشست غیرتعاملی WinRM خطای غیرکشنده‌ی `Exception setting "OutputEncoding": "The handle is invalid."` در `stderr` ثبت می‌کند (در تست SMART fallback مشاهده شد). **پیشنهاد:** قرار دادن `[Console]::OutputEncoding = ...` داخل `try { ... } catch {}` یا اجرا فقط در حالت لوکال (`isLocal`).
