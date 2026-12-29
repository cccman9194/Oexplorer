# Oexplorer

**Oexplorer**는 **SoA(Struct-of-Arrays) 인메모리 초고속 검색 엔진**과 **SQLite FTS5 본문 역색인**을 결합하고, Windows 파일 탐색기의 모든 네이티브 기능을 완벽하게 지원하는 Windows 10/11 대체 파일 탐색기입니다.

## 주요 기능

### 1. 초고속 검색 엔진 (`Oexplorer.Core`)
- **SoA 인메모리 플랫 배열 인덱스 (`FileIndex`)**: 파일 메타데이터와 사전 소문자화·한글 초성 버퍼를 연속 배열로 RAM에 상주시켜 수십만 개 파일도 수 밀리초(ms) 내에 검색합니다.
- **멀티코어 `Parallel` + `ReadOnlySpan` 검색**: 힙 할당(GC)을 극소화한 병렬 검색.
- **고급 검색 문법**:
  - **한글 초성 검색**: `ㅊㅈㅂㄱㅅ` → `최종보고서.docx`
  - **확장자**: `ext:pdf;docx;xlsx`
  - **크기**: `size:>10mb`, `size:<500kb`
  - **수정일**: `dm:today`, `dm:7d`, `dm:2026`
  - **제외어 / 유형 / 경로**: `-임시`, `file:`, `dir:`, `path:폴더명`
- **압축 바이너리 스냅샷 (`index.bin`) & 실시간 감시 (`FileSystemWatcher`)**: 재실행 시 즉시 인덱스를 복원하고, 외부 파일 변경을 실시간 증분 반영합니다.
- **SQLite FTS5 (WAL, BM25) 백그라운드 본문 검색**: 텍스트/코드 및 Office(`.docx`/`.xlsx`/`.pptx`)·한글(`.hwpx`) 본문 스니펫 검색 지원.

### 2. Windows 파일 탐색기 네이티브 기능 (`Oexplorer.App`)
- **진짜 Windows 셸 우클릭 컨텍스트 메뉴 (`IContextMenu`/`IContextMenu2`/`IContextMenu3`)**: 7-Zip, 반디집, VS Code, Git, 연결 프로그램, 보내기, 속성 등 시스템의 모든 셸 확장 메뉴 그대로 지원.
- **COM `IFileOperation` & `CF_HDROP` 클립보드**: 복사, 잘라내기, 붙여넣기, 휴지통/영구 삭제, 이름 바꾸기, 충돌 대화상자, 실행 취소 기록 및 기존 Windows 탐색기와의 양방향 드래그 앤 드롭 100% 호환.
- **멀티 탭 & 듀얼 패널 (`F3`)**: 자유로운 스플리터 비율 조절, 좌/우 대칭 네비게이션 바(뒤로/앞으로/상위 폴더/내 PC/폴더 복제), 활성 패널 포커스 연동(상단 초고속 검색바 자동 반영), 컬럼 헤더 드래그 폭 조정(`이름`·`수정한 날짜`·`유형`·`크기`·`위치`).
- **세션 자동 저장 및 복원**: 종료 시 열려 있던 모든 탭, 활성 탭, 오른쪽 듀얼패널 폴더 및 패널 크기 비율을 저장하여 재실행 시 그대로 복원합니다.
- **빠른 액세스(즐겨찾기)**: 폴더와 파일 모두 고정 가능 (우클릭 메뉴, Windows 셸 즐겨찾기 동기화, `⭐` 버튼/`Ctrl+D`, 드래그 앤 드롭).
- **비동기 미리보기 (`Alt+P`) & UI 가상화**: 이미지·문서·코드 미리보기, 라이트/다크 테마, 설정에서 사용자 단위(HKCU) 탐색기 통합 지원.

## 다운로드 및 설치

[Releases](../../releases) 페이지에서 아래 파일을 다운로드할 수 있습니다.
- `OexplorerSetup.exe`: Windows 정식 설치 마법사 (한국어/영어, 바탕화면/시작메뉴 바로가기, 우클릭 'Oexplorer로 열기' 통합 옵션, 언인스톨러 포함)
- `Oexplorer.exe`: 무설치 단일 실행 파일 (Self-Contained x64, .NET 런타임 포함)

## 소스에서 빌드

필수 도구: [.NET 10 SDK](https://dotnet.microsoft.com/), [Inno Setup 6](https://jrsoftware.org/isinfo.php)

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
