# Windows 검증

## 자동 검증

Windows x64에서 README의 빌드 절차로 의존성을 설치한 뒤 전체 솔루션 테스트를 실행합니다. 렌더러 단독 테스트는 다음 명령으로 실행합니다.

```powershell
npm --prefix src/Modules/Starboard.Modules.Terminal/Presentation/Renderer test
```

솔루션은 모듈 참조 방향, 모니터별 좌표 계산, 도킹 상태 전환, 설정 복구, 렌더러 메시지와 ConPTY 수명을 검사합니다. 실제 ConPTY를 사용하는 통합 테스트와 가상 모니터·작업표시줄을 사용하는 정책 테스트가 함께 있습니다. 각 ZIP은 배포 스크립트가 직접 풀어 앱의 빌드 커밋, 필수 파일, 사용 가능한 셸을 확인합니다.

실제 WPF/WebView2 모드 전환을 실행하려면 테스트 전용 Windows 데스크톱에서 다음 명령을 사용합니다. PowerShell 7과 WebView2 Runtime이 필요합니다. 별도 데이터 폴더를 사용하며 테스트 중에는 창이 표시됩니다.

```powershell
$env:WEBVIEW2_USER_DATA_FOLDER = Join-Path (Get-Location) 'out/live-webview'
$env:STARBOARD_TEST_LIVE_WINDOW_MODES = '1'
dotnet test tests/Starboard.IntegrationTests --filter TestCategory=LiveWindowModes
Remove-Item Env:STARBOARD_TEST_LIVE_WINDOW_MODES, Env:WEBVIEW2_USER_DATA_FOLDER
```

## 작업표시줄과 모니터

다음 항목은 장비와 세션에 따라 달라지며 수동 확인이 필요합니다.

- 창을 다른 앱에 둔 상태에서 도킹 패널을 표시하고 작업표시줄 자동 숨김을 전환합니다. 포커스, 입력 중 패널 위치, 작업표시줄 노출을 확인합니다.
- 100%, 125%, 150%, 200% 배율에서 패널과 작업표시줄 경계를 비교합니다. 서로 다른 배율의 모니터 사이에서 창을 이동한 뒤 외부 모니터를 분리·재연결합니다.
- 도킹 상태에서 Ctrl+Alt+E를 두 번 눌러 원래 크기를 확인합니다. 전체 화면 앱, 가상 데스크톱 전환, Explorer 재시작, RDP 재접속 후 포커스와 트레이도 확인합니다.

## 화면 모드와 테마

- 탭에서 PowerShell의 `$PID`와 현재 경로를 확인한 뒤 일반 창과 도킹 모드를 왕복합니다. 진행 중인 작업, 탭 순서, PID와 경로가 유지되는지 비교합니다.
- 일반 창에서 Snap, 최소화, 최대화와 닫기 후 트레이 복원을 확인합니다. CRT Green을 포함한 각 테마에서 제목 표시줄, 선택 텍스트, 스크롤바와 최소 창 크기를 확인합니다.
- 셸을 종료한 뒤 다시 시작합니다. 렌더러 복구 후에도 살아 있는 셸에 입력할 수 있는지 확인합니다.

## 탭과 입력

- 한글 IME 조합 중 후보 선택, 확정과 취소를 시험합니다. 여러 줄 붙여넣기 확인, Ctrl+C 인터럽트와 Ctrl+Shift+C 복사를 각각 확인합니다.
- 탭을 끌어 옮긴 뒤 활성 탭, 검색, 강조 표시와 백그라운드 명령의 출력을 확인합니다.
- 저장한 한 줄 명령을 현재 탭에 붙여넣습니다. 사용자가 Enter를 누를 때 실행되는지 확인하고 앱을 다시 실행해 목록을 확인합니다. 개인 명령이나 비밀 값은 테스트에 사용하지 마세요.
