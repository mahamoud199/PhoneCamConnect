# بناء PhoneCam Connect على لابتوب محمود (Windows 10)

الهدف: أول نسخة تنفيذية حقيقية وأول كاميرا افتراضية ظاهرة — لا خصائص جديدة قبل إثبات التكامل.

## قبل البدء
- [ ] تثبيت تطبيق Muse على اللابتوب، تسجيل الدخول بنفس الحساب، تفعيل File system access وComputer use من الإعدادات.
- [ ] فك ضغط PhoneCamConnect-source.zip في مجلد ثابت، مثلاً `C:\PhoneCamConnect`.
- [ ] تثبيت: Android Studio (+ Android SDK)، ‏.NET 8 SDK، ‏Visual Studio 2022 (عبء Desktop development with C++ + Windows SDK)، ‏ffmpeg وإضافته إلى PATH، ‏OBS للاختبار.
- ملاحظة: Muse على سطح المكتب لا يشغّل أوامر Terminal؛ أوامر البناء تُشغَّل من داخل التطبيقات أو بيدك، وأنا أتابع النقر والملفات والأخطاء معك.

## الترتيب (حسب مراجعة ChatGPT، 22 ديسمبر 2026)
1. [ ] بناء برنامج Windows: افتح `windows\PhoneCamConnect\PhoneCamConnect.csproj` في Visual Studio وابنِ (Build). تأكد أن `schema.sql` بجانب ملف exe الناتج.
2. [ ] اختبار محاكي الهاتف: شغّل `tools\fake_phone.py` من مجلد المشروع وتحقق أن برنامج Windows يستقبل الإطارات ويعرض المعاينة والإحصائيات.
3. [ ] بناء فلتر الكاميرا: ابنِ مشروع DirectShow في `windows\directshow` بنسختي x64 وx86 حسب `windows\directshow\README.md`، وسجّل DLL كمدير (regsvr32). التطبيقات نفسها لا تحتاج صلاحيات مدير بعد التسجيل.
4. [ ] التحقق في OBS: أضف Video Capture Device واختر «PhoneCam Connect». النجاح الأول = ظهور الاسم وتدفق إطارات دون انهيار.
5. [ ] بناء APK: افتح مجلد `android\` في Android Studio، ابنِ وثبّت على الهاتف (API 26+).
6. [ ] الهاتف Wi-Fi: نفس الشبكة للهاتف واللابتوب، افتح التطبيقين، وافق على الاقتران من الهاتف، ابدأ البث بجودة Standard 720p30 أولاً.
7. [ ] USB لأقل تأخير: `adb forward tcp:47811 tcp:47811` و`adb forward tcp:47812 tcp:47812` ثم زر USB في برنامج Windows.
8. [ ] أخيراً Zoom ثم Teams: اختيار كاميرا «PhoneCam Connect».

## معايير قبول أول نسخة
- بناء Windows وAPK دون أخطاء، نجاح Fake Phone، ظهور الكاميرا في OBS.
- Wi-Fi مستقر 720p@30، تأخير أقل من 200ms تقريباً، استقرار 30 دقيقة.
- عند انقطاع الهاتف: حالة Disconnected دون انهيار الفلتر أو التطبيق.

## عند أي خطأ بناء
لا تغيّر الكود عشوائياً. صوّر رسالة الخطأ كاملة (أو انسخها) وأرسلها لي؛ أصلح الملف المسؤول وأعيد الحزمة، ونتابع مع ChatGPT مرحلة مرحلة كما طلبت.
