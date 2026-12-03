# Starboard for Windows 아키텍처

## 모듈과 수명

앱은 하나의 WPF 호스트로 배포됩니다. `Starboard.Windows`가 모듈의 public contract를 조합하고 창, 설정 적용, 트레이 및 종료 순서를 조정합니다. `Terminal`은 ConPTY, 셸 탐색, 탭과 렌더러를, `DesktopIntegration`은 Win32 창 정책, 모니터, 작업표시줄과 전역 단축키를, `Preferences`는 테마와 설정 저장을 소유합니다. 모듈끼리는 서로 참조하지 않으며 참조 방향은 아키텍처 테스트로 검사합니다.

## 창, 작업표시줄과 DPI

도킹은 작업표시줄과 모니터의 최신 화면 좌표로 패널을 배치합니다. 시스템 작업 영역을 예약하지 않으며 백그라운드 재배치에는 비활성 이동 정책을 적용합니다. 패널 안을 클릭하면 셸에 입력할 수 있습니다. 확장 시 원래 도킹 위치를 기억하고, 입력 또는 확장 중에는 자동 숨김 전환에서 안전한 위치를 유지합니다.

일반 창은 같은 창 핸들과 렌더러를 유지하면서 Windows 제목 표시줄, 크기 조절, 작업표시줄 버튼과 Snap을 사용합니다. 도킹 정책은 일반 창 위치를 덮어쓰지 않습니다. 정상 상태의 창 위치와 크기는 모니터 작업 영역을 기준으로 복구하며, 배율 변경 시 해당 창의 DPI로 DIP와 픽셀 사이를 변환합니다. 일반 창의 제목 표시줄 테마는 지원되는 DWM 특성으로 적용하며 지원되지 않으면 시스템 표시를 사용합니다.

전체 화면 감지와 가상 데스크톱 조회 실패에는 보수적으로 대응합니다. 가상 데스크톱 연동은 문서화된 IVirtualDesktopManager를 사용하며 모든 데스크톱 고정은 제공하지 않습니다. Explorer가 재시작하면 트레이와 창 배치 정보를 다시 구성합니다. 실제 장비 검증 절차는 [Windows 검증](test-plan.md)에 있습니다.

## 셸과 렌더러

각 탭에는 장시간 실행되는 셸과 ConPTY가 있습니다. 입출력과 resize를 분리하며, 종료·다시 시작은 해당 탭에서 처리합니다. 출력 흐름 제어로 읽기 속도를 조절합니다. 셸과 렌더러의 수명이 독립적이므로 렌더러 복구 후 살아 있는 셸에 다시 연결할 수 있습니다. 작업공간 복원은 저장된 탭 구성으로 새 셸을 엽니다.

렌더러는 Unicode, VT 제어 시퀀스, 선택 및 IME를 처리하는 xterm.js를 WebView2에 호스팅합니다. ANSI 파서를 새로 작성하는 유지보수 비용과 WPF 네이티브 컨트롤 후보의 호환성 검증 범위를 고려한 선택입니다. 앱에는 잠금 파일에서 생성한 JavaScript, CSS와 라이선스를 포함합니다. WebView2 Evergreen Runtime은 사용자의 Windows 환경에서 제공합니다. 앱은 실행 중 외부 CDN에 의존하지 않습니다.

## 설정과 데이터

설정·작업공간·저장 탭·저장 명령은 사용자별 로컬 JSON에 기록합니다. 앱이 설정을 저장할 때는 임시 파일과 교체 절차를 사용합니다. 진단 로그는 동작 이름과 제한된 오류 메타데이터를 기록합니다. 텍스트 명령과 터미널 출력을 공유할 필요가 없습니다. 파일 위치와 보관 정책은 [사용 안내](../README.md#개인정보와-로컬-데이터)에 있습니다.

## 참고 자료

- [Windows Pseudoconsole](https://learn.microsoft.com/en-us/windows/console/pseudoconsoles)
- [WM_DPICHANGED](https://learn.microsoft.com/en-us/windows/win32/hidpi/wm-dpichanged)
- [SetWindowPos](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowpos)
- [DWM 창 특성](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute)
- [IVirtualDesktopManager](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ivirtualdesktopmanager)
- [원본 Starboard 분석](architecture-reference.md)
