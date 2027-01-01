# RomStudio

تطبيق ويندوز (64-بت) يقرأ رومات سامسونج، يستخرج ملفاتها وتطبيقاتها، ويشغّل هاتف أندرويد وهمي: أندرويد 17 أو 10 مع Google Play، أو إصدار قريب من إصدار الروم.

- يقرأ: ZIP كامل، ‏`AP_*.tar.md5`، أو صورة قسم (`super` / `system` بصيغة img أو ext4 أو lz4).
- نظام سامسونج نفسه لا يقلع على الكمبيوتر. الهاتف الوهمي هو محاكي أندرويد الرسمي من جوجل.
- الأقسام بصيغة EROFS أو F2FS تُحفظ كصورة كاملة بدون فك.
- ملفات العمل والمحاكي في `C:\ProgramData\RomStudio`. احذف المجلد لإزالة كل شيء.

## التنزيل

[تنزيل RomStudio.exe](https://github.com/eyasalshibli10-del/RomStudio/raw/main/download/RomStudio.exe) (ويندوز 10 أو 11، 64-بت، بدون تثبيت)

تشغيل الهاتف الوهمي يحتاج تفعيل Virtualization من BIOS وWindows Hypervisor Platform من ميزات ويندوز.

## البناء

    dotnet publish src/App -c Release -o dist

الاختبارات تعمل على لينكس وتحتاج `mkfs.ext4` و`img2simg` و`lz4`:

    dotnet test tests
