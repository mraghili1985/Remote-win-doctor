# راهنمای تست ریموت (نسخه‌ی Native / بدون PowerShell)

این فایل برای تست مسیرهای **ریموت** است که فقط نوشته شده‌اند ولی هنوز روی دو ماشین واقعی اجرا نشده‌اند.
بخش «پرامپت برای ایجنت لوکال» در انتها را می‌توانید مستقیم به یک ایجنت (مثلاً Claude Code روی ماشین میزبان) بدهید.

## ۱. چه چیزی عوض شده؟

قبلاً هر کاری با `powershell.exe -ExecutionPolicy Bypass -File temp.ps1` (و برای ریموت `Invoke-Command`) انجام می‌شد.
حالا بیشتر بخش‌ها از API خود ویندوز استفاده می‌کنند و اگر مسیر Native خطا بدهد، خودکار به اسکریپت قبلی برمی‌گردند
(در لاگ برنامه یک خط `... falling back to PowerShell...` می‌آید).

| لایه | فایل | کار |
|---|---|---|
| اتصال | `Services/CimSessionFactory.cs` | نشست CIM: لوکال درون‌پروسه‌ای، ریموت با WSMan و اعتبارنامه (`SecureString`) |
| ابزار مشترک | `Services/NativeTarget.cs` | CIM، سرویس‌ها (`Win32_Service`)، رجیستری (`StdRegProv`)، فایل‌ها از طریق `\\ip\C$` |
| رجیستری | `Services/NativeRegistry.cs` | همه‌ی هایوها، حذف/ساخت کلید، خروجی `.reg` برای بکاپ |
| تشخیص | `Services/CimDiagnosticCollector.cs` | تشخیص عمیق + RecentErrors (endpoint: `POST /api/diagnose-cim`) |
| اسنپ‌شات و Fixها | `SnapshotHelper.cs`، `IssueFixes.cs` | `TakeNative`، `RunFixNative` |
| مانیتور زنده | `LiveMonitorHelper.cs` | حلقه‌ی CIM به‌جای PowerShell همیشه‌روشن |
| سلامت دیسک | `StorageHealthNative.cs` | NVMe/ATA SMART، **فقط لوکال** |
| بهینه‌ساز | `OptimizerNative.cs` | ۷ مرحله |
| Windows Repairs | `WindowsRepairNative.cs` | اسکن + ۸ تعمیر |
| شبکه/آفیس | `OfficeActionsNative.cs` | DNS، Discovery، باگ پرینتر، SMB، تسک هفتگی، تست سرعت |
| Toolbox | `ToolboxNative.cs` | ۷ ابزار + Startup Manager |
| راه‌اندازی | `RemoteSetupHelper.cs` | `.bat` مقصد بدون PowerShell |

**هنوز PowerShell:** ویزارد شبکه آفیس (`OfficeNetworkWizard`)، DevDb، Rescue، Boot Repair، نصب درایور،
دستور سفارشی، endpointهای وب `/api/*` (به‌جز `diagnose-cim`) و دکمه‌ی «Defender exclusions for activators».

## ۲. نکته‌ی مهم: «ریموت» واقعاً باید ماشین دیگری باشد

`PowerShellExecutor.IsLocalTarget` هر IP که متعلق به **همین PC** باشد (127.0.0.1، نام ماشین، IPهای کارت‌های شبکه) را «لوکال» می‌گیرد.
پس تست با IP خودِ همین ماشین مسیر ریموت را نمی‌آزماید. لازم دارید:

- یک ماشین مجازی (Hyper-V / VMware / VirtualBox) یا یک PC دیگر در همان شبکه، با ویندوز ۱۰/۱۱/سرور.
- یک حساب **ادمین** روی آن ماشین با رمز.

## ۲.۱ وضعیت پایه‌ی مقصد: «تمیز» یا «از قبل راه‌اندازی‌شده»

اگر روی مقصد قبلاً روش قدیمی راه‌اندازی WinRM (اسکریپت PowerShell / `winrm quickconfig`) اجرا شده، Listener، قانون فایروال، `TrustedHosts` و غیره از قبل هست و **مسیر راه‌اندازیِ جدید (`RemoteSetupTarget.bat`) و ایرادهای یک PC دست‌نخورده تست نمی‌شوند**. نتیجه‌ی چنین تستی خوش‌بینانه است.

قواعد:

- **قبل از هر چیز** در `REMOTE_TEST_RESULTS.md` بنویسید مقصد کدام حالت بود: `clean` (هرگز راه‌اندازی نشده، بهتر از همه: VM اسنپ‌شات‌دار) یا `pre-configured` (و با چه روشی قبلاً راه‌اندازی شده).
- خروجی این دستورها را روی مقصد ثبت کنید (قبل از اجرای `.bat`):

```bash
sc query WinRM
winrm enumerate winrm/config/listener
netsh advfirewall firewall show rule name=all | findstr /i "5985 WinRM"
reg query HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v LocalAccountTokenFilterPolicy
```

- اگر مقصد `pre-configured` است، پیش از **تست ۰** این‌ها را برگردانید (روی VM بهتر است به‌جای دستی، به اسنپ‌شات تمیز برگردید):

```bash
winrm delete winrm/config/Listener?Address=*+Transport=HTTP
netsh advfirewall firewall delete rule name="RemoteWinDoctor WinRM"
sc config WinRM start= demand
net stop WinRM
```

- **تست ۰ (🟡، پیش‌نیاز بقیه):** روی مقصد تمیز فقط `RemoteSetupTarget.bat` را اجرا کنید (نه چیز دیگر) و ثبت کنید: هر ۳ مرحله `[OK]` شد؟ بعد از آن `Test-NetConnection <IP> -Port 5985` موفق است؟ و تست ۱ (تشخیص عمیق) بدون هیچ دست‌کاری دیگری جواب می‌دهد؟ هر مرحله‌ای که دستی لازم شد (TrustedHosts، `C$`، `LocalAccountTokenFilterPolicy`) را **جداگانه به‌عنوان یافته** بنویسید، چون یعنی `.bat` یا راهنما ناقص است.
- یک‌بار هم از برنامه‌ی میزبان، *Set up this PC* (TrustedHosts) را روی میزبانِ تمیز امتحان کنید، نه فقط وقتی `TrustedHosts` از قبل `*` است.

## ۳. آماده‌سازی ماشین مقصد (یک‌بار، به‌عنوان Administrator)

۱. از برنامه: *Remote Setup → Save target setup script* تا `RemoteSetupTarget.bat` روی Desktop ساخته شود (یا از `RemoteSetupHelper.GetTargetSetupScriptContent()`).
۲. آن را روی مقصد با **Run as administrator** اجرا کنید. فقط `sc`، `winrm`، `netsh`، `ipconfig` به کار می‌برد.
۳. IP نمایش‌داده‌شده را یادداشت کنید.
۴. بررسی دستی از میزبان:

```bash
# باید پورت باز باشد
Test-NetConnection <IP-مقصد> -Port 5985
```

۵. اگر مقصد عضو دامنه نیست، روی **میزبان** (به‌عنوان Admin) یک‌بار:

```bash
winrm set winrm/config/client @{TrustedHosts="<IP-مقصد>"}
```

(یا از دکمه‌ی *Set up this PC* در برنامه که همین را با `*` می‌زند.)

۶. برای بخش‌هایی که فایل کار می‌کنند (پاک‌سازی Temp، اسنپ‌شات اندازه‌ها، بکاپ `.reg`) سهم `C$` باید از میزبان قابل دسترسی باشد:

```bash
net use \\<IP-مقصد>\C$ /user:<USER> <PASS>
dir \\<IP-مقصد>\C$\Windows
net use \\<IP-مقصد>\C$ /delete
```

اگر خطای ۵ (Access denied) گرفتید، روی مقصد (ادمین محلیِ غیر از Administrator داخلی):
`LocalAccountTokenFilterPolicy` را فقط برای تست و با آگاهی از ریسکش روی `1` بگذارید.

## ۴. ماتریس تست

علامت‌ها: 🟢 فقط خواندنی و بی‌خطر · 🟡 تغییر ملایم و برگشت‌پذیر · 🔴 تغییر جدی (فقط روی VM اسنپ‌شات‌دار)

### ۴.۱ مسیر CIM (بدون PowerShell)

| # | تست | چطور | انتظار |
|---|---|---|---|
| 1 | 🟢 تشخیص عمیق ریموت | برنامه: IP+کاربر+رمز → *Run Diagnostics*. یا `curl -X POST http://localhost:5055/api/diagnose-cim -H "Content-Type: application/json" -d "{\"Ip\":\"<IP>\",\"Username\":\"<USER>\",\"Password\":\"<PASS>\"}"` | JSON با `"Collector":"cim"` و مشخصات **ماشین مقصد** (نه میزبان). `Health.Issues` شامل مورد `events` اگر خطای ۲۴ ساعت اخیر باشد |
| 2 | 🟢 RecentErrors ریموت | همان خروجی #1، بخش `RecentErrors` | تا ۵ رویداد `Time/ProviderName/Id/Message` از لاگ System مقصد (مسیر `Win32_NTLogEvent`) |
| 3 | 🟢 اسنپ‌شات | Turbo Optimizer → فقط مرحله‌ی اول (یا `SnapshotHelper.TakeNative`) | `Host` = نام مقصد، `TempMB`، `UpdateCacheMB` معقول (نیاز به `C$`) |
| 4 | 🟢 مانیتور زنده | *Live monitor → Start* | هر ~۲ ثانیه نمونه‌ی cpu/ram/disk/top مقصد؛ Stop باید بدون خطا قطع کند |
| 5 | 🟢 Windows Repairs (اسکن) | *Windows Repairs* روی مقصد | ۸ ردیف مثل لوکال؛ اگر کاربر لاگین روی مقصد نیست، موارد per-user خالی‌اند (فقط هایوهای بارشده) |
| 6 | 🟢 Toolbox | Resource snapshot، Battery، Recent errors، Largest files | خروجی مقصد. *Largest files* ممکن است دقیقه‌ها طول بکشد (از طریق `C$`) |
| 7 | 🟢 Startup Manager (لیست) | *Startup Manager* | لیست ورودی‌های مقصد؛ ستون Scope = نام کاربر |
| 8 | 🟡 Startup Manager (toggle) | یک مورد را غیرفعال و دوباره فعال کنید | ذخیره می‌شود؛ در Task Manager مقصد همان وضعیت دیده شود |
| 9 | 🟡 Fix: Fast Startup | بعد از اسکن، دکمه‌ی *Turn off* | `RWD\|ok\|Fast Startup turned off` |
| 10 | 🟡 DNS | Office → DNS: Google سپس *back to automatic* | سرورهای DNS کارت فعال مقصد عوض و برگردد (`ipconfig /all` روی مقصد) |
| 11 | 🟡 Windows Repairs: Proxy/WU | فقط اگر مشکلی نشان داده شد | پیام ok + مسیر بکاپ `C:\ProgramData\RemoteWinDoctor\RegBackup-*` روی **مقصد** |
| 12 | 🔴 بهینه‌ساز | *Run optimization* (فقط روی VM) | ۷ خط `STEP n:`، سپس اسنپ‌شات قبل/بعد؛ SysMain غیرفعال، پلن High Performance، ReTrim |
| 13 | 🔴 Free up space | Fix مربوط به C: | فضای آزادشده گزارش شود؛ سرویس‌های `wuauserv` و `bits` دوباره Running شوند |

### ۴.۲ چیزهایی که عمداً ریموت ندارند (باید به PowerShell برگردند یا پیام بدهند)

| ابزار | رفتار مورد انتظار روی ریموت |
|---|---|
| سلامت دیسک (SMART) | اسکریپت PowerShell اجرا می‌شود (IOCTL باید روی خود ماشین دیسک اجرا شود) |
| Memory test، Export drivers، Duplicate files، LAN speed test، Weekly maintenance | `null` → fallback به اسکریپت؛ یا نتیجه‌ی مربوط به مقصد با PowerShell Remoting |
| Rescan devices | fallback به PowerShell |

برای تایید fallback، به خط‌های لاگ `falling back to PowerShell` دقت کنید.

### ۴.۳ بخش‌های لوکال که روی ادمین‌بودن حساب‌اند
- SMART برای NVMe/ATA فقط با **Run as administrator** داده می‌دهد (روی VM معمولاً SAS است و چیزی برنمی‌گردد).
- تعمیرها، بهینه‌ساز و Fixها بدون ادمین پیام `Administrator rights needed` یا شکست می‌دهند.

## ۵. چک‌لیست عیب‌یابی

| علامت | علت محتمل | راه‌حل |
|---|---|---|
| `The WinRM client cannot process the request` / زمان‌گذشت | WinRM یا فایروال 5985 | اجرای `.bat` مقصد؛ `Test-NetConnection -Port 5985` |
| `Access is denied` روی CIM | حساب ادمین نیست یا UAC فیلتر | ادمین محلی/دامنه؛ `LocalAccountTokenFilterPolicy` (فقط تست) |
| `Cannot open the admin share \\ip\C$ (error 5/53/1219)` | سهم C$ بسته، File Sharing خاموش، یا اتصال قبلی با کاربر دیگر | `net use * /delete`؛ فعال‌کردن File and Printer Sharing |
| شناسه‌ی SID به‌جای نام کاربر | حساب قابل ترجمه نیست (ریموت) | طبیعی؛ فقط ظاهر |
| `Win32_PowerPlan` خطا (RDP) | محدودیت RDP | برنامه خودش fallback می‌گیرد |
| مقادیر لوکال را نشان می‌دهد نه مقصد | IP شما متعلق به همین PC بود | IP ماشین دیگر را بزنید (بند ۲) |

## ۶. دستورهای مفید

```bash
# بیلد
dotnet build RemoteWinDoctor.Desktop
dotnet build RemoteWinDoctor

# اجرای وب (پورت 5055) برای تست curl
dotnet run --project RemoteWinDoctor --urls http://localhost:5055

# مقایسه‌ی مسیر قدیمی و جدید (باید دو خروجی هم‌ساختار باشند)
curl -s -X POST http://localhost:5055/api/diagnose     -H "Content-Type: application/json" -d "{\"Ip\":\"<IP>\",\"Username\":\"<USER>\",\"Password\":\"<PASS>\"}" -o ps.json
curl -s -X POST http://localhost:5055/api/diagnose-cim -H "Content-Type: application/json" -d "{\"Ip\":\"<IP>\",\"Username\":\"<USER>\",\"Password\":\"<PASS>\"}" -o cim.json
```

تفاوت‌های مورد انتظار بین `ps.json` و `cim.json`: کلید `Collector`، و `PowerScheme` که در CIM گاهی فقط GUID است.

## ۷. پرامپت برای ایجنت لوکال

> روی این ماشین (میزبان) پروژه‌ی `Remote-win-doctor` را بیلد کن (`dotnet build RemoteWinDoctor`). سپس سرور وب را روی پورت 5055 اجرا کن.
> ماشین مقصد: IP=`<IP>`، کاربر=`<USER>`، رمز=`<PASS>` (رمز را در هیچ فایل یا لاگی ذخیره نکن).
> فقط تست‌های 🟢 از `REMOTE_TEST_GUIDE.md` را اجرا کن (۱ تا ۷)، و برای هر کدام خروجی واقعی را با ستون «انتظار» مقایسه کن.
> برای هر تست یکی از این نتیجه‌ها را بنویس: PASS، FAIL (با متن خطا) یا FALLBACK (اگر در لاگ `falling back to PowerShell` آمد).
> تست‌های 🟡 و 🔴 را فقط بعد از تایید صریح من اجرا کن و فقط اگر مقصد یک VM اسنپ‌شات‌دار است.
> در پایان جدولی با ستون‌های «تست / نتیجه / خطا یا نکته» بساز و اگر چیزی در کد ایراد داشت، شماره‌ی خط و پیشنهاد اصلاح بده، ولی کد را خودت تغییر نده.
> **حتماً نتیجه‌ها را کامیت و پوش کن** (بند ۸): فایل `REMOTE_TEST_RESULTS.md` را بساز، روی همین شاخه (`native-api-migration`) کامیت کن و `git push` بزن. بدون پوش شدن نتیجه‌ها، تست تمام‌شده حساب نمی‌شود.

## ۸. ثبت و کامیت نتیجه‌ها (اجباری)

نتیجه‌ی تست‌ها باید داخل گیت باشد تا بعداً بررسی شود. بعد از پایان تست‌ها:

۱. فایل `REMOTE_TEST_RESULTS.md` را در ریشه‌ی پروژه بسازید، با این قالب:

```markdown
# نتیجه‌ی تست ریموت
- تاریخ و ساعت:
- میزبان (OS / نسخه):
- مقصد (OS / VM یا فیزیکی / IP آخرین بخش مخفی شود مثل 192.168.1.xxx):
- کامیت تست‌شده (`git rev-parse --short HEAD`):

| # | تست | نتیجه (PASS/FAIL/FALLBACK/SKIPPED) | خروجی یا خطای واقعی (کوتاه) | نکته |
|---|---|---|---|---|
| 1 | تشخیص عمیق ریموت | | | |
| ... | | | | |

## ایرادهای کد (اختیاری)
- فایل:خط — شرح — پیشنهاد
```

۲. **هیچ رمز، توکن، یا IP کامل و نام کاربری حساس** در این فایل و در لاگ‌های ضمیمه ننویسید.
۳. اگر خروجی‌های خام لازم است، آن‌ها را در `test-results/` به‌صورت فایل متنی کوتاه بگذارید (بدون اطلاعات حساس).
۴. کامیت و پوش:

```bash
git checkout native-api-migration
git add REMOTE_TEST_RESULTS.md test-results/
git commit -m "Add remote test results"
git push origin native-api-migration
```

۵. بعد از پوش، در پیام نهایی بنویسید «نتایج پوش شد» به‌همراه هش کامیت، تا نتیجه‌ها بررسی شوند. کد برنامه را خودتان تغییر ندهید؛ فقط نتیجه‌ها و پیشنهادها.

## یافته‌ی تست روی مقصد تمیز (192.168.1.79)

`RemoteSetupTarget.bat` به‌تنهایی روی ویندوز تمیز کافی نیست. دو مورد دستی لازم است (بدون PowerShell):

```bash
:: 1) حساب ادمین محلیِ غیر از Administrator داخلی (UAC token filtering) — فقط برای تست
reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v LocalAccountTokenFilterPolicy /t REG_DWORD /d 1 /f
:: 2) سهم C$ (فقط برای کارهای فایلی): قانون File and Printer Sharing برای پورت 445
netsh advfirewall firewall set rule group="File and Printer Sharing" new enable=yes profile=private
```

پروفایل شبکه‌ی مقصد باید `Private` باشد تا قانون ۴۴۵ فعال شود. بدون این‌ها تشخیص با `Access is denied` و کارهای فایلی با خطای ۶۷ شکست می‌خورند.

> به‌روزرسانی: `RemoteSetupTarget.bat` حالا بعد از ۳ مرحله دو مرحله‌ی **اختیاری با پرسش Y/N** دارد: (A) `LocalAccountTokenFilterPolicy=1` و (B) File and Printer Sharing فقط برای شبکه‌ی Private (پورت ۴۴۵). برای تست مقصد تمیز، فایل را دوباره از برنامه‌ی جدید (`Portable/RemoteWinDoctor.Desktop.exe`) بگیرید و در هر دو پرسش `Y` بزنید. دستورهای دستی بالا دیگر لازم نیستند. اگر شبکه‌ی مقصد Public است، (B) اثری ندارد تا آن را Private کنید.

> **محدوده‌ی تست (تصمیم کاربر):** فعلاً وب‌اپ (`RemoteWinDoctor`، پورت 5055 و endpointهای `/api/*`، از جمله `curl` به `diagnose-cim`) **خارج از تست و توسعه** است. همه‌ی تست‌ها فقط از **برنامه‌ی دسکتاپ** (`Portable/RemoteWinDoctor.Desktop.exe`) انجام شود؛ هر جا بالا `curl` یا سرور وب آمده، رد شود.
