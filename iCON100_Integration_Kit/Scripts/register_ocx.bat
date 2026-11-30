@echo off
:: =========================================================================
:: Script tự động đăng ký ActiveX COM Control StarInterface.ocx vào Windows
:: Yêu cầu: Chạy với quyền Administrator (Run as Administrator)
:: =========================================================================

echo Dang kiem tra quyen Administrator...
net session >nul 2>&1
if %errorLevel% neq 0 (
    echo [LOI] Vui long nhap chuot phai vao file nay va chon "Run as administrator"!
    echo.
    pause
    exit /b 1
)

set SCRIPT_DIR=%~dp0
set OCX_PATH=%SCRIPT_DIR%..\Libs\StarInterface.ocx

if not exist "%OCX_PATH%" (
    echo [LOI] Khong tim thay file StarInterface.ocx tai: "%OCX_PATH%"
    pause
    exit /b 1
)

echo Dang dang ky StarInterface.ocx...
regsvr32.exe /s "%OCX_PATH%"

if %errorLevel% equ 0 (
    echo [THANH CONG] Da dang ky StarInterface.ocx vao Windows thanh cong!
) else (
    echo [LOI] Dang ky that bai voi ma loi: %errorLevel%
    echo Thu chay thu cong: regsvr32 "%OCX_PATH%" de xem chi tiet loi.
)

echo.
pause

