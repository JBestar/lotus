@echo off
chcp 65001 > nul
setlocal

echo ========================================================
echo   LotusOddEven.App 업데이트 배포 파일 빌드 스크립트
echo ========================================================
echo.

:: 배포할 버전 입력받기
set /p VERSION="배포할 새 버전 번호를 입력하세요 (예: 1.0.1.0): "

if "%VERSION%"=="" (
    echo [오류] 버전 번호가 입력되지 않았습니다. 창을 닫습니다.
    pause
    exit /b
)

:: 폴더 이름을 lotus-버전 형식으로 지정
set OUT_DIR=.\publish\lotus-%VERSION%

echo.
echo [0/4] 실행 중인 앱 종료 중...
taskkill /f /im LotusOddEven.App.exe > nul 2>&1
dotnet build-server shutdown > nul 2>&1
echo [1/4] 기존 %OUT_DIR% 폴더 정리 중...
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%"

echo [2/4] Release 빌드 및 배포 파일 생성 중 (한국어/영어 전용, PDB 제외)...
dotnet publish src\LotusOddEven.App\LotusOddEven.App.csproj ^
  -c Release ^
  -r win-x64 ^
  --self-contained true ^
  -p:PublishSingleFile=false ^
  -p:DebugType=None ^
  -p:DebugSymbols=false ^
  -p:SatelliteResourceLanguages="ko%3Ben" ^
  -o "%OUT_DIR%"

if %errorlevel% neq 0 (
    echo.
    echo [오류] 빌드에 실패했습니다. 위의 에러 메시지를 확인하세요.
    pause
    exit /b
)

echo [3/4] 잔여 PDB 파일 최종 확인 및 정리 중...
del /s /q "%OUT_DIR%\*.pdb" > nul 2>&1

echo [4/4] 카드맵 포함 중...
set CARD_MAP=%~dp0appdata\card_map.json
if not exist "%CARD_MAP%" (
    echo [오류] 카드맵 파일이 없습니다: %CARD_MAP%
    pause
    exit /b
)
if not exist "%OUT_DIR%\appdata" mkdir "%OUT_DIR%\appdata"
copy /y "%CARD_MAP%" "%OUT_DIR%\appdata\card_map.json" > nul
if %errorlevel% neq 0 (
    echo [오류] 카드맵 복사에 실패했습니다.
    pause
    exit /b
)

echo.
echo ========================================================
echo   완료되었습니다!
echo   생성 경로: %OUT_DIR%
echo   이제 이 폴더 안의 파일들을 서버에 업로드하세요.
echo ========================================================
echo.
pause
