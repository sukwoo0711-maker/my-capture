# MyCapture

엑셀 사양 표와 자주 쓰는 코드를 에디터 위에 띄워 두고, 보면서 코딩하다가 원문 그대로 붙여 넣는 Windows 핀 도구입니다.

<img src="docs/media/readme-demo-ko.gif" width="720" alt="코드 위에 반투명하게 띄운 엑셀 레지스터 표 핀, Ctrl+더블클릭으로 원문을 복사해 에디터에 붙여 넣은 #if·#define 구문 핀, 뒤 창 클릭을 허용해 아래 터미널에 입력하는 핀이 차례로 나오는 장면">

<a href="https://apps.microsoft.com/detail/9PB33MC095VR?referrer=appbadge&amp;cid=gh-readme&amp;mode=full"><img src="https://get.microsoft.com/images/ko%20dark.svg" width="200" alt="Microsoft Store에서 받기"></a>

광고·계정 없이 무료이고 회사 업무에도 씁니다. 캡처와 글자 인식, 번역은 이 PC 안에서 처리하며, 소스 코드는 이 저장소에 MIT 라이선스로 공개되어 있습니다. Windows 11과 Windows 10 버전 22H2(x64·x86)에서 실행하며, ARM64 PC에서는 Windows 11이 필요합니다. 소개 페이지는 <https://mimiloaf.com/mycapture/>입니다.

새 버전이 있으면 앱에서 알려 줍니다. Store와 GitHub 설치형은 **업데이트**로 설치하고, 포터블은 릴리스 페이지에서 새 ZIP을 받습니다. 자동 확인은 **설정 > 정보·지원 > 새 버전 자동 확인**에서 끌 수 있습니다. 배포 형식별 동작과 연결 주소는 [업데이트 안내](docs/install.md#업데이트)에 있습니다.

Windows 10 버전 22H2의 32비트(x86) 호환판은 Windows 기본 OCR을 사용합니다. AI OCR과 로컬 번역은 64비트판에서 사용할 수 있습니다. x86 설치·포터블 패키지는 GitHub 배포용이며 Store 패키지는 x64입니다.

## 기본 캡처 도구와 다른 점

**엑셀 표와 코드를 원문째 띄우는 핀.** 엑셀에서 범위를 복사해 핀으로 띄우면 엑셀이 클립보드에 함께 넣는 그림을 그대로 보여 주므로 글꼴·채우기·테두리가 시트에서 보던 모양 그대로입니다. 셀 값은 탭 구분 원문으로 핀에 붙어 있습니다. 색 정보를 함께 복사하는 에디터나 웹 페이지에서 복사한 코드는 색과 들여쓰기를 유지한 코드 핀이 되고, 웹 페이지나 Word에서 복사한 글은 제목·굵게·목록을 살린 핀이, 그 밖의 텍스트는 글자 그대로 그린 핀이 됩니다. 엑셀이나 에디터에서 `Ctrl+C`를 누른 뒤 `F3`을 누르면 복사한 내용이 핀으로 뜨고, 에디터의 입력 위치는 그대로 남습니다. 핀에서 `Ctrl+더블클릭`은 원문 텍스트만, `Ctrl+C`는 원문 텍스트와 이미지를 함께 복사합니다. 알림과 오른쪽 클릭 메뉴가 무엇을 복사하는지 알려 주며, 메뉴의 **이미지만 복사**는 텍스트를 넣지 않습니다.

**코드를 덮지 않는 핀 조작.** 핀 위에서 `Ctrl+휠`을 굴리면 불투명도가 20–100%로 바뀌고, 오른쪽 클릭 메뉴의 '뒤 창 클릭 허용'을 켜면 핀이 떠 있는 자리에서도 아래 창을 클릭해 입력합니다. 휠로 10–800% 확대·축소합니다. `Shift+F3`으로 핀을 모두 숨기거나 다시 보이고, 앱을 다시 실행하면 열려 있던 핀이 다시 뜹니다. 최근 닫은 핀은 20개까지 위치·배율·불투명도 그대로 다시 엽니다. 핀은 작업 표시줄과 `Alt+Tab` 목록에 나타나지 않습니다.

**이미지 속 글자 복사.** 데이터시트나 웹 문서를 캡처한 이미지 핀도 `Ctrl+더블클릭`하면 이 PC에서 한국어·영어 글자를 인식해 복사합니다. `Ctrl+Shift+C`로 캡처하면 캡처가 클립보드에 복사되므로, 이어서 `F3`을 누르면 그 캡처가 핀이 됩니다. 이미지 속 표는 CSV·Markdown·탭 구분 형식으로 복사합니다. 텍스트 인식 결과 창의 **번역** 보기는 영어 문단과 표 칸을 이 PC에서 한국어로 옮겨 원문 옆에 번호를 붙여 보여 줍니다. 번역 모델(약 247 MB)은 처음 번역을 켤 때 한 번 내려받으며, 설정에서 삭제할 수 있습니다.

**창 제목과 글자로 찾는 라이브러리.** 캡처할 때 창 제목을 함께 저장하고, 이미지 속 글자는 이 PC에서 인식해 둡니다. 파일 이름이나 오류 메시지의 한 구절로 캡처를 찾을 수 있고, 녹화한 MP4도 같은 라이브러리에서 재생합니다.

**공유 전 주석과 개인정보 가리기.** 이슈에 붙일 화면에는 편집기에서 화살표·텍스트·단계 번호를 넣고 블러나 모자이크로 일부를 가립니다. `Ctrl+Shift+R`을 누르면 화면 속 이메일 주소, 카드번호, IP 주소, 한국 전화번호와 주민등록번호 형태의 숫자, GitHub 토큰·AWS 액세스 키·`sk-`로 시작하는 API 키를 찾아 가림막을 씌웁니다. 가림막은 저장하기 전에 옮기거나 지울 수 있습니다.

**자유형과 편집기 조작**

`F`로 자유형과 사각형을 전환해도 같은 캡처 화면에서는 그리던 영역이 유지됩니다. 마우스를 누른 채 `Backspace`로 윤곽을 조금씩 되감고 남은 끝점부터 이어 그립니다. `G`로 떨림 보정을 켭니다. 편집기에서는 겹친 도형을 같은 자리에서 반복 클릭해 선택합니다. 사각형과 타원 크기를 조절하면서 `Shift`로 비율을, `Alt`로 중심을 고정합니다. 두 키를 함께 사용할 수 있습니다. 핀이나 도형을 옮기거나 크기를 바꾸다가 `Esc`를 누르면 원래 위치와 크기로 돌아갑니다.

**도구를 잠시 사용하기**

편집기에서 `Space`를 누른 채 드래그하면 이미지를 옮겨 볼 수 있습니다. 기본 키인 `V`는 선택, `Shift+E`는 지우개입니다. 짧게 누르면 도구를 바꿉니다. 누른 채 작업하거나 0.3초 이상 누르면 키를 놓은 뒤 이전 도구로 복귀합니다. 드래그 중이면 마우스를 놓을 때 복귀합니다.

핀에서 편집을 다시 요청하면 작업 중인 편집기가 열립니다. 이미지를 잘라 저장하면 같은 핀에서 보던 부분을 가능한 한 같은 자리에 유지합니다. 원래 핀이 닫혔거나 바뀐 경우 라이브러리에 저장된 편집본을 **새 핀으로 열기**로 불러올 수 있습니다.

**여러 장을 한 번에 캡처하기.** `Ctrl+Shift+C`를 누르고 **더보기**에서 **다중 영역 캡처**나 **연속 캡처**를 선택합니다. 라이브러리에서 여러 이미지를 골라 가로·세로·격자로 합칠 수 있습니다.

## 핀 조작

| 핀에서 | 동작 |
|---|---|
| `Ctrl+C` | 원문이 있는 핀은 원문 텍스트와 이미지, 그림 핀은 이미지 복사. 서식을 살린 핀은 서식까지 복사 |
| `Ctrl+더블클릭` | 원문 텍스트만 복사. 이미지 핀은 이 PC에서 인식한 글자를 복사 |
| `Ctrl+E` | 이미지 핀을 편집기로 열기. 편집기에서 `Ctrl+S`로 저장하면 같은 핀에 반영 |
| `F2` | 글자 선택. 고른 부분만 `Ctrl+C`로 복사하고 `Esc`로 끝냄. 표 핀에서는 `Shift+Space`가 행, `Ctrl+Space`가 열 선택 |
| `F5` | 화면에서 캡처해 띄운 핀을 같은 자리의 지금 화면으로 바꾸기. `Ctrl+Z`로 되돌리기 |
| `Shift+더블클릭` | 작은 미리 보기로 접기·펼치기 |
| 접힌 핀 더블클릭 | 원래 크기로 펼치기. `Alt`를 누른 채 마우스를 올리면 잠시 미리 보기 |
| `Ctrl+휠` | 불투명도 20–100% |
| 휠, `+`·`-` | 확대·축소 10–800%, 100%에서 한 번 정지 |
| 가운데 클릭 | 100% 크기와 처음 불투명도로 되돌리기 |
| 드래그 | 화면 가장자리와 다른 핀에 붙여 이동. `Shift`를 누르면 붙이기 해제 |
| 오른쪽 클릭 | 이미지 편집, 접기·펼치기, 뒤 창 클릭 허용, 원문 텍스트 복사, 닫은 핀 다시 열기, 저장, 모두 닫기 |
| `Esc` | 닫기 |

뒤 창 클릭을 허용한 핀은 클릭을 받지 않으므로 `Shift+F3`을 두 번 누르거나 트레이 메뉴의 '모든 핀 클릭 허용 해제'로 되돌립니다.

## 기본 단축키

| 동작 | 새 설치 기본값 | 비고 |
|---|---|---|
| 클립보드 이미지·텍스트·표를 핀으로 띄우기 | `F3` | 4.5.0부터 새 설치 기본값. 트레이 메뉴의 '클립보드를 핀으로 띄우기'로도 실행. PNG 투명도와 텍스트/표 원문을 보존. GitHub 첨부 URL을 만든 뒤에는 추출한 GitHub 이미지 URL을 핀으로 띄움 |
| 영역 캡처 | `Ctrl+Shift+C` | 캡처는 클립보드에 복사되므로 이어서 `F3`을 누르면 핀이 됩니다. 캡처 직후 뜨는 작은 카드에서는 클릭하거나 `Alt+Q`를 누른 뒤 `E` 편집, `S` 저장, `T` 텍스트 복사 |
| 핀 모두 숨기기/보이기 | `Shift+F3` | 4.5.0부터 새 설치 기본값. 트레이 메뉴의 '핀 모두 숨기기'로도 실행 |
| 닫은 핀 다시 열기 | `Ctrl+Shift+F3` | 최근에 닫은 핀부터 다시 열기. 이전 버전에서 업데이트하면 키가 비어 있을 때 한 번 지정하고, 지정해 둔 키는 유지 |
| 영역 녹화 시작/중지 | `Ctrl+Shift+X` | 같은 키로 녹화 종료. 시스템 소리는 기본으로 꺼져 있고, 녹화 컨트롤의 소리 단추나 설정 → 녹화에서 켬 |
| 라이브러리 열기 | `Ctrl+Shift+Z` | 이미지·동영상 조회 및 재생. MyCapture 편집기에서는 다시 실행 |
| 동영상 음소거 / 음소거 해제 | `M` | 플레이어·영상 편집기에서 소리가 있는 영상에 사용. 선택은 두 창이 공유하고 다음 실행에도 유지 |
| 클립보드 이미지를 GitHub 첨부 URL로 | 설정에서 지정(예: `F9`) | 설정한 이슈 Write 칸에 붙여 넣고 user-attachments URL을 복사 |
| 편집기 개인정보 가리기 | `Ctrl+Shift+R` | 편집기 안에서. 이 PC에서 인식한 개인정보 후보를 편집 가능한 가림막으로 추가 |
| 편집기 워터마크 추가 | `S` | 편집기 안에서. 한 번 등록한 로고나 블로그 이름을 등록한 위치에 일반 이미지로 추가. 처음에는 이미지 파일을 고르고, 오른쪽 클릭 메뉴에서 이미지 변경, 불투명도, 표시 방식, 등록 해제 |
| 편집기 빠른 저장 | `Ctrl+S` | 편집기 안에서. PNG 저장 후 편집된 이미지를 클립보드에 복사하고 편집기를 닫음 |
| 편집기 다른 이름으로 저장 | `Ctrl+Shift+S` | 편집기 안에서. 저장 위치를 고른 뒤 PNG 저장, 클립보드 복사 후 편집기를 닫음 |
| 핀 이미지 빠른 저장 | `Ctrl+S` | 핀에 포커스가 있을 때 원본 PNG 저장 |
| 핀 이미지 다른 이름으로 저장 | `Ctrl+Shift+S` | 오른쪽 클릭 메뉴에서도 실행 가능 |

새로 설치하면 영역 캡처 `Ctrl+Shift+C`, 영역 녹화 `Ctrl+Shift+X`, 라이브러리 열기 `Ctrl+Shift+Z`, 클립보드 핀 `F3`, 핀 모두 숨기기 `Shift+F3`, 닫은 핀 다시 열기 `Ctrl+Shift+F3`이 정해져 있습니다. 앞의 네 키는 다른 프로그램이 먼저 등록한 같은 키도 MyCapture가 먼저 처리하므로, MyCapture가 실행 중인 동안에는 다른 프로그램의 같은 단축키(예: 파일 탐색기의 `F3` 검색, 편집기의 `Ctrl+Shift+Z` 다시 실행)가 동작하지 않습니다. 처음 실행할 때 **핵심 단축키** 안내가 이를 알리며, 키를 바꾸거나 먼저 처리를 끄려면 **설정 → 단축키**를 엽니다. GitHub 첨부는 필요한 사람이 설정에서 지정합니다. 이전 버전부터 쓰던 설정은 저장된 키를 그대로 유지하고, 비어 있던 닫은 핀 다시 열기에만 `Ctrl+Shift+F3`을 한 번 지정합니다.

단축키는 설정에서 바꿀 수 있습니다. 그 밖의 전역 단축키, 창 제목 기록, 빠른 저장 파일명 규칙은 [기능과 화면](docs/features.md#기본-단축키)에 정리했습니다.

## 문서

- [사용법 가이드](docs/guides/README.md): 기능별 사용법과 녹화 → GIF 내보내기
- [기능과 화면](docs/features.md): 전체 기능 목록과 화면
- [설치와 배포](docs/install.md): Store 설치본과 GitHub 릴리스의 설치 파일·포터블 ZIP, `SHA256SUMS.txt` 확인, 설치 로그와 종료 코드, 사용자 데이터 위치, 개인정보와 네트워크
- [소스에서 빌드](docs/build.md): .NET 10 SDK 준비, 빌드와 테스트, 자체 진단(self-test)
- [7.1.0 릴리스 노트](docs/releases/7.1.0-release-notes.md)와 [이전 릴리스 노트](docs/releases/)
- [지원](https://github.com/sukwoo0711-maker/mycapture-support)과 [개인정보처리방침](https://mimiloaf.com/mycapture/privacy/)
- [소개 페이지](https://mimiloaf.com/mycapture/)와 게시자 [Mimiloaf](https://mimiloaf.com/). 메일 문의는 [support@mimiloaf.com](mailto:support@mimiloaf.com)으로 보내 주십시오.

보안 문제는 공개 이슈에 재현 자료를 올리지 말고 [`SECURITY.md`](SECURITY.md)의 비공개 신고 절차를 따르십시오. 개발 참여 방법은 [`CONTRIBUTING.md`](CONTRIBUTING.md)를 참고하십시오.

## 라이선스

MyCapture 자체 코드에는 [MIT License](LICENSE)가 적용됩니다. 배포 패키지에 포함되는 .NET/WPF 런타임과 기타 구성요소는 각각의 라이선스를 따르며, 자세한 출처와 배포 고지는 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)에서 확인할 수 있습니다.

---

## English

A Windows pinning tool that keeps your Excel spec table and go-to code snippets above the editor, so you can code while you look and paste the original text back.

<img src="docs/media/readme-demo-en.gif" width="720" alt="A translucent Excel register table pinned above code, an #if/#define snippet pin whose original text is copied with Ctrl+double-click and pasted into the editor, and a click-through pin above a terminal">

<a href="https://apps.microsoft.com/detail/9PB33MC095VR?referrer=appbadge&amp;cid=gh-readme&amp;mode=full"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Get it from Microsoft Store"></a>

Free, including for work, with no ads and no account. Capture, text recognition and translation run on this PC, and the source code is in this repository under the MIT License. MyCapture runs on Windows 11 and Windows 10 version 22H2 (x64 or x86); ARM64 PCs need Windows 11. Website: <https://mimiloaf.com/en/mycapture/>

The app automatically checks for new versions and shows an update notice. **Update** installs the new version for Store and GitHub setup installs; portable copies open the release page for a new ZIP. Turn off automatic checks in **Settings > About & support > Check for new versions automatically**. See [update behavior and network destinations](docs/install.md#english-summary).

The 32-bit (x86) compatibility edition for Windows 10 version 22H2 uses Windows OCR. AI OCR and local translation are available in the x64 edition. GitHub provides x64 and x86 setup and portable packages; the Store package is x64.

### What it adds to Snipping Tool

**Pins that keep Excel tables and code as text.** Copy a range in Excel and pin it: the pin shows the picture Excel puts on the clipboard, so fonts, fills and borders look the way they do in the sheet, and the cell values stay attached as tab-separated text. Code copied from a web page, or from an editor that includes colors, becomes a code pin with its colors and indentation. Text copied from a web page or Word keeps its headings, bold text and lists; other text is drawn as plain text. Press `Ctrl+C` in Excel or your editor, then `F3`, and what you copied becomes a pin while your cursor stays in the editor. On a pin, `Ctrl`+double-click copies only the original text and `Ctrl+C` copies the original text together with the image. The notice and the right-click menu say which one is copied, and **Copy image only** in the menu leaves the text out.

**Pins that stay out of your way.** `Ctrl`+wheel over a pin sets its opacity from 20 to 100%, and Click through to windows behind in its right-click menu lets you click and type in the window underneath. The wheel zooms from 10 to 800%. `Shift+F3` hides or shows all pins, pins that are open when you quit come back at the next launch, and up to 20 recently closed pins reopen with their position, zoom and opacity. Pins stay out of the taskbar and the `Alt+Tab` list.

**Text out of images.** Ctrl+double-click an image pin, such as a datasheet or a web page you captured, to copy its Korean or English text, recognized on this PC. A `Ctrl+Shift+C` capture goes to the clipboard, so `F3` right after it pins the capture. Tables in images can be copied as CSV, Markdown or tab-separated text. The **Translate** view of the text recognition window translates English paragraphs and table cells into Korean on this PC and lists them numbered beside the original. The translation model (about 247 MB) is downloaded once when you first turn translation on, and can be deleted in Settings.

**A library you search by window title and text.** Each capture keeps the title of the window it came from, and the text in the image is recognized on this PC. Find a capture by a file name or a phrase from an error message; screen recordings play in the same library.

**Freeform and editing controls**

Use `F` to switch between a freeform outline and a rectangle without losing either in the current capture. Hold the mouse button and press `Backspace` to rewind a stroke, then continue from its new endpoint. Press `G` for smoothing. In the editor, click repeatedly in place to cycle through overlapping shapes. Hold `Shift` to keep the proportions of a rectangle or ellipse and `Alt` to resize from its center. Both keys work together. Press `Esc` during a move or resize to restore the pin or shape.

**Temporary tools**

Hold `Space` and drag to pan the image. The default shortcuts are `V` for selection and `Shift+E` for the eraser. Tap to switch tools. Use the tool while holding its key, or hold for at least 300 ms, to return to the previous tool on release. A drag in progress finishes first.

Editing a pin again returns to the open editor. Saving a crop keeps the visible image area in place where possible. If the original pin closed or changed, choose **Open as new pin** to bring the saved edit back from the library.

**Several captures at once.** Press `Ctrl+Shift+C`, open **More** and choose **Multiple regions** or **Continuous capture**. In the library, select two or more pictures to combine them side by side, stacked or in a grid.

**Markup and redaction before you share.** Add arrows, text and step numbers in the editor, and blur or mosaic parts of the image. Press `Ctrl+Shift+R` and Auto-redact covers email addresses, card numbers, IP addresses, Korean phone and resident registration numbers, and secrets such as GitHub tokens, AWS access keys and API keys that start with `sk-`. You can move or delete each cover before you save.

### Pin controls

| On a pin | Action |
|---|---|
| `Ctrl+C` | Copy the original text and the image on a pin that keeps its source, only the image on an image pin. A formatted pin copies its formatting too |
| `Ctrl`+double-click | Copy only the original text; on an image pin, copy text recognized on this PC |
| `Ctrl+E` | Open an image pin in the editor; saving there with `Ctrl+S` updates the same pin |
| `F2` | Select text; `Ctrl+C` copies only the selection and `Esc` ends it. On a table pin, `Shift+Space` takes the row and `Ctrl+Space` the column |
| `F5` | Replace a pin captured from the screen with what is there now; `Ctrl+Z` takes it back |
| `Shift`+double-click | Collapse to a thumbnail or expand |
| Double-click a collapsed pin | Expand to the original size; hold `Alt` over it for a short preview |
| `Ctrl`+wheel | Opacity, 20–100% |
| Wheel, `+` / `-` | Zoom, 10–800%; stop once at 100% |
| Middle-click | Back to 100% and the initial opacity |
| Drag | Snap to screen edges and other pins; hold `Shift` to bypass snapping |
| Right-click | Collapse or expand, Click through to windows behind, Copy original text, Reopen closed pin, Save, Close all |
| `Esc` | Close |

A click-through pin does not take clicks, so press `Shift+F3` twice or choose Turn off click through on all pins in the tray menu.

### Default shortcuts

| Action | Default on a new install |
|---|---|
| Pin the clipboard image, text or table | `F3` (new installs from 4.5.0); also Pin clipboard in the tray menu |
| Region capture | `Ctrl+Shift+C` (the capture goes to the clipboard, so `F3` pins it; on the small card that appears, click it or press `Alt+Q`, then `E` edit, `S` save, `T` copy text) |
| Hide or show all pins | `Shift+F3` (new installs from 4.5.0); also in the tray menu |
| Reopen closed pin | `Ctrl+Shift+F3`; an update assigns it once if the command has no key, and keeps a key you chose |
| Start or stop region recording | `Ctrl+Shift+X`; system audio is off by default, turn it on with the recording control's audio button or in Settings → Recording |
| Open the library (redo inside MyCapture editors) | `Ctrl+Shift+Z` |
| Mute or unmute a video | `M` in the player or video editor when the video has audio; both windows share the choice and remember it across sessions |
| Turn the clipboard image into a GitHub attachment URL | Assign in Settings (for example `F9`) |
| Redact personal data (in the editor) | `Ctrl+Shift+R` |
| Add your watermark (in the editor) | `S` (the first time you choose the picture; right-click the button to change it, set its opacity and style, or remove it) |
| Save the editor image or the focused pin | `Ctrl+S` (the editor also copies the image and closes) |
| Save as | `Ctrl+Shift+S` (the editor also copies the image and closes) |

A new install sets `Ctrl+Shift+C` for region capture, `Ctrl+Shift+X` for recording, `Ctrl+Shift+Z` to open the library, `F3` to pin the clipboard, `Shift+F3` to hide or show all pins and `Ctrl+Shift+F3` to reopen a closed pin. MyCapture takes the first four even when another app registered them first, so while it runs those apps' same shortcuts (such as `F3` search in File Explorer or `Ctrl+Shift+Z` redo in editors) do not work. The first launch says so in a **Core shortcuts** notice; change the keys or turn this off in **Settings → Shortcuts**. The GitHub attachment shortcut stays unassigned. Settings from earlier versions keep their saved keys; only Reopen closed pin gets `Ctrl+Shift+F3` once if it had none.

All shortcuts can be changed in Settings.

### Documents

Most documents are in Korean. [Install and release files](docs/install.md#english-summary) ends with an English summary. Support is in the [support repository](https://github.com/sukwoo0711-maker/mycapture-support#mycapture-support), and the privacy policy is on [mimiloaf.com](https://mimiloaf.com/en/mycapture/privacy/). Report security issues as described in [`SECURITY.md`](SECURITY.md). The product page is [mimiloaf.com/en/mycapture](https://mimiloaf.com/en/mycapture/), MyCapture is published by [Mimiloaf](https://mimiloaf.com/en/), and you can email [support@mimiloaf.com](mailto:support@mimiloaf.com). MyCapture is licensed under the [MIT License](LICENSE).
