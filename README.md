# PARS IPTV — نسخه ویندوز ۱۰ و ۱۱ (EXE)

نسخه دسکتاپ **PARS IPTV** برای ویندوز ۱۰ (از جمله LTSC) و ویندوز ۱۱ با موتور داخلی **LibVLC** (بدون نیاز به نصب .NET یا کدک اضافی)، دقیقاً بر اساس فایل `IR_IPTV_final.m3u` بدون هیچ‌گونه دستکاری.

## امکانات
- رابط کاربری شیک و راست‌به‌چپ فارسی با منوهای کاملاً دکمه‌ای
- پخش/توقف، ۱۰ ثانیه جلو و عقب، شبکه قبلی/بعدی و بازگشت به پخش زنده
- انتخاب دستی کیفیت پخش (HLS)
- تقویت واقعی و تمیز صدا تا ۲۰۰٪ با اکولایزر شفافیت گفتار (مناسب اسپیکرهای ضعیف لپ‌تاپ)
- اسکرین‌شات تمیز از تصویر شبکه (ذخیره در `Pictures\PARS-IPTV`)
- ضبط زنده ویدیو با کیفیت اصلی (ذخیره در `Videos\PARS-IPTV`)
- نمایش اطلاعات کامل کدک و استریم + جدول پخش (EPG) برای ۴ شبکه خبری
- حالت تمام‌صفحه (`F11` / `Esc`) و تغییر نسبت تصویر

## ساخت خودکار فایل EXE با GitHub Actions
1. یک ریپازیتوری جدید در گیت‌هاب (مثلاً `PARS-IPTV-Windows`) بسازید.
2. محتویات این پروژه را Push کنید:
```bash
git init
git add .
git commit -m "PARS IPTV Windows v2.0.0"
git branch -M main
git remote add origin https://github.com/YounesH-Dev/PARS-IPTV-Windows.git
git push -u origin main
```
3. وارد تب **Actions** → **Build PARS IPTV Windows EXE** شوید و از بخش **Artifacts** فایل **PARS-IPTV-Windows-EXE** را دانلود، استخراج و `PARS-IPTV.exe` را اجرا کنید.
