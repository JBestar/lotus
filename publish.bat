@echo off
chcp 65001 > nul
setlocal

echo ========================================================
echo   LotusOddEven.App 업데이트 배포 파일 빌드 스크립트
echo ========================================================
echo.

:: 현재 버전 읽기
set CSPROJ=%~dp0src\LotusOddEven.App\LotusOddEven.App.csproj
set CUR_VERSION=
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "[regex]::Match([IO.File]::ReadAllText('%CSPROJ%'), '<Version>([^<]+)</Version>').Groups[1].Value"`) do set CUR_VERSION=%%V

if "%CUR_VERSION%"=="" (
    echo [오류] 프로젝트 파일에서 현재 버전을 찾지 못했습니다: %CSPROJ%
    pause
    exit /b
)

:: 다음 버전 계산 (마지막 자리 +1, 9를 넘으면 윗자리로 올림 - 구버전 앱의 문자열 버전 비교 호환)
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "$p = @('%CUR_VERSION%'.Split('.') | ForEach-Object { [int]$_ }); $i = $p.Count - 1; $p[$i]++; while ($i -gt 0 -and $p[$i] -gt 9) { $p[$i] = 0; $i--; $p[$i]++ }; $p -join '.'"`) do set NEXT_VERSION=%%V

echo 현재 버전: %CUR_VERSION%
:ASK_VERSION
set ANSWER=
set /p ANSWER="버전을 올리시겠습니까? (y: %NEXT_VERSION% 로 올림 / 엔터: %CUR_VERSION% 유지): "
if "%ANSWER%"=="" (
    set VERSION=%CUR_VERSION%
    goto VERSION_DONE
)
if /i "%ANSWER%"=="y" (
    set VERSION=%NEXT_VERSION%
    goto WRITE_VERSION
)
echo y 또는 엔터만 입력하세요.
goto ASK_VERSION

:WRITE_VERSION
echo 프로젝트 파일에 버전 %VERSION% 기록 중...
powershell -NoProfile -Command "$p='%CSPROJ%'; $t=[IO.File]::ReadAllText($p); foreach($n in 'Version','FileVersion','AssemblyVersion'){ $t=$t -replace ('<'+$n+'>[^<]*</'+$n+'>'), ('<'+$n+'>%VERSION%</'+$n+'>') }; [IO.File]::WriteAllText($p, $t, (New-Object Text.UTF8Encoding $false))"
findstr /C:"<FileVersion>%VERSION%</FileVersion>" "%CSPROJ%" > nul
if errorlevel 1 (
    echo [오류] 프로젝트 파일에 버전을 기록하지 못했습니다.
    pause
    exit /b
)

:VERSION_DONE
echo 빌드할 버전: %VERSION%

:: 폴더 이름을 lotus-버전 형식으로 지정
set OUT_DIR=.\publish\lotus-%VERSION%

echo.
echo [0/4] 실행 중인 앱 및 빌드 프로세스 종료 중...
taskkill /f /t /im LotusOddEven.App.exe > nul 2>&1
dotnet build-server shutdown > nul 2>&1
taskkill /f /im VBCSCompiler.exe > nul 2>&1
taskkill /f /im MSBuild.exe > nul 2>&1
:: 프로세스 종료 후 파일 잠금 해제를 위해 2초 대기
timeout /t 2 /nobreak > nul

echo [1/4] 기존 %OUT_DIR% 및 임시 빌드 캐시 정리 중...
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%"

:: Cursor가 감시하지 않는 Windows 임시 폴더에 빌드용 obj/bin 경로 지정
set BUILD_TEMP=%TEMP%\LotusReleaseBuild
if exist "%BUILD_TEMP%" rmdir /s /q "%BUILD_TEMP%"

echo [2/4] Release 빌드 및 배포 파일 생성 중 (한국어/영어 전용, PDB 제외)...
dotnet publish src\LotusOddEven.App\LotusOddEven.App.csproj ^
  -c Release ^
  -r win-x64 ^
  --self-contained true ^
  -p:PublishSingleFile=false ^
  -p:DebugType=None ^
  -p:DebugSymbols=false ^
  -p:SatelliteResourceLanguages="ko%3Ben" ^
  -p:UseSharedCompilation=false ^
  -p:CustomBuildTemp="%BUILD_TEMP%" ^
  --disable-build-servers ^
  -o "%OUT_DIR%"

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
