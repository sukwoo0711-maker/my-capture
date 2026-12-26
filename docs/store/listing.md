# Microsoft Store 목록 초안

Partner Center의 Store 목록과 제출 옵션에 붙여 넣을 문구입니다. 한국어(ko-KR)와 영어(en-US) 목록을 함께 작성합니다.

2026-10-20 핀 중심으로 다시 썼습니다. MyCapture의 핵심 쓰임은 코딩하는 동안 엑셀 사양 표와 자주 쓰는 코드를 에디터 위에 띄워 두고 원문 그대로 다시 붙여 넣는 것이고, 개인정보 가리기는 공유 전 정리 기능으로 뒤에 둡니다. 핀을 띄우는 키는 F3 하나로 씁니다. 복사한 표·코드도, Ctrl+Shift+C로 캡처한 화면도 F3으로 띄웁니다. 캡처 카드의 P는 소개하지 않습니다.

이 문구는 4.5.0 동작을 기준으로 합니다. 새 설치에서 F3 클립보드 핀, Shift+F3 핀 모두 숨기기·보이기, 핀의 Ctrl+C 원문 복사, 다음 실행 때 열린 핀 다시 띄우기가 4.5.0으로 들어갔습니다.

2026-10-21 Gemini·Grok 외부 평가 합의안 2절에 따라 설명과 기능 목록을 다시 정리했습니다. 설명 첫 단락은 짧은 설명 하나로 줄이고, 단축키와 메뉴는 한 절에 모았습니다. 기능 줄은 단축키가 아니라 하는 일로 시작합니다. 녹화에 소리가 없다는 점은 설명·기능 줄·9번 캡션에 다른 항목과 같은 크기로 적고, 스크롤 캡처 한도(40프레임·32,760픽셀·256MB)를 밝혔습니다. 검색어는 핀·표·코드 단어로 바꿨습니다. 이 변경은 다음 제출 때 Partner Center에 입력합니다.

2026-11-10 검색 노출을 다시 재고 검색어와 첫 문단을 바꿨습니다. 한국 Store 공개 검색에서 MyCapture는 '캡처' 24위, '캡쳐' 51위, '화면 캡처' 65위였고, 검색어에 넣어 둔 '핀'과 '화면 고정'으로도 상위 120개 안에 나오지 않았습니다. '스크린샷', 'OCR', '번역'도 같았습니다. 미국 Store에서는 'screenshot', 'screen capture', 'pin to screen', 'OCR' 모두 상위 100개 안에 없었습니다. 그래서 '띄우기' 계열 검색어를 사람들이 실제로 치는 낱말(캡쳐, 스크린샷, 텍스트 추출 OCR, 이미지 번역)로 바꾸고, 짧은 소개와 설명 첫 문단에 같은 낱말을 넣었습니다. 설명과 기능 목록에는 빠져 있던 번역을 더했습니다. 짧은 소개와 첫 문단의 한국어 문안은 2026-10-30 초안(PR #201)을 따랐습니다. 측정은 `storeedgefd.dsx.mp.microsoft.com/v9.0/pages/searchResults`를 검색어별로 읽은 값이고, 제출이 게시된 뒤 1주일쯤 지나 같은 방법으로 다시 잽니다.

2026-12-22 7.0.0에서 시스템 소리 녹음을 넣으면서 녹화에 소리가 없다는 문장을 설명, 기능 줄, 9번 캡션에서 모두 뺐습니다. 개인정보처리방침에도 같은 내용을 더해야 합니다.

2026-12-24 7.1.0에서 웹 페이지와 Word의 서식을 살린 글 핀을 넣으면서 설명의 핀 항목과 기능 목록에 글 핀을 더했습니다.

2026-12-25 7.1.0의 스크롤 캡처가 화면을 120장까지 이어 붙이게 되어, 설명과 기능 목록의 한도를 40프레임에서 화면 120장으로 바꿨습니다.

## 공통 항목

- **제품 이름**: 두 언어 모두 `MyCapture`. 패키지 DisplayName과 같습니다.
- **예약해 둔 이름**: `MyCapture - 캡처·가리기·핀`, `MyCapture - Screenshot, Redact & Pin` (2026-10-20 예약). Store 정책 10.1.1은 제품 이름에 설명 문구나 키워드를 넣지 못하게 하므로 목록에는 쓰지 않습니다. 설명어는 짧은 소개 첫 문장과 검색어에 넣었습니다. 예약한 이름은 3개월 안에 제출에서 쓰지 않으면 풀릴 수 있습니다.
- **Store ID**: `9PB33MC095VR`, https://apps.microsoft.com/detail/9PB33MC095VR
- **게시자 표시 이름**: `Mimiloaf`(2026-10-21 Partner Center 승인, 4.5.2 제출부터). 계정 설정 > Legal info > Contact info의 Publisher name에서 바꿉니다. 바꾸면 계정이 추가 검토를 받고, 이후 패키지는 승인된 이름으로 `package-store.ps1 -PublisherDisplayName 'Mimiloaf'`처럼 다시 만들어야 합니다. 패키징 값은 [README](README.md)의 패키지 ID 표에 있습니다.
- **개발자(Developed by)**: `MyCapture`
- **저작권**: `Copyright (c) 2026 MyCapture`
- **범주**: 생산성 또는 사진 및 비디오
- **가격**: 무료
- **개인정보처리방침 URL**: `https://mimiloaf.com/mycapture/privacy/` (2026-10-24 제출 17부터. 원문은 지원 저장소의 `PRIVACY.md`이고, 사이트 페이지는 그 main 판에서 만듭니다.)
- **지원 연락처**: `support@mimiloaf.com` (문의 창구 안내는 지원 저장소 README에 있습니다)
- **웹 사이트**: `https://mimiloaf.com/mycapture/` (2026-10-24 제출 18부터. 그 전에는 `https://mimiloaf.com`)
- **앱 타일 아이콘(선택)**: 패키징 결과물 `StoreListingIcon-300.png`
- **스크린샷**: `build\store-shots\compose.py`로 만드는 언어별 9장(2560×1440)입니다. 그래파이트 바탕에 장마다 짧은 제목 한 줄과 실제 창을 크게 넣습니다. 순서는 엑셀 레지스터 표 핀과 코드, `#define` 코드 핀 원문 붙여넣기, 뒤 창 클릭 허용, 캡처 후 F3으로 핀, 이미지 핀 글자 복사, 핀 숨기기·다시 열기, 라이브러리 검색, 공유 전 주석·가리기, 'Windows 캡처 도구에 더해지는 것' 비교 카드입니다. 제목은 `build\store-shots\scenes.json`에 있고, 언어별 스크린샷 캡션을 같은 순서로 넣습니다. 2026-11-19 제출 33(6.0.0.0)에 6.0 화면으로 다시 렌더한 `artifacts/store/screenshots/6.0.0/{ko,en}` 9장씩을 올렸습니다. 장면과 순서는 그대로이고, 1번 부제는 앱 표기에 맞춰 '불투명도', 7번은 언어마다 검색창 폭이 달라 라이브러리 창 전체 폭을 0.6배로 넣었습니다. 이전 판 `ux461`·`ux453`·`4.5.0-pin`·`4.4.0`은 `artifacts/store/screenshots/`에 그대로 있습니다.
- **트레일러**: 2026-11-19 제출 33부터 6.0 화면으로 만든 언어별 45초 쇼릴을 목록 맨 위 트레일러로 씁니다. 파일은 `artifacts/promo-2026-10-18/reel-600/MyCapture-showreel-600-ko-store-1080p60-under10mb.mp4`와 `reel-600-en/MyCapture-showreel-600-en-store-1080p60-under10mb.mp4`(1920×1080 60fps, 약 9.3MB, 브라우저 업로드 한도 10MB 아래), 썸네일은 같은 폴더의 `-thumbnail-1920x1080.png`, 자막은 같은 폴더의 `.vtt`입니다. 썸네일 제목은 "MyCapture 6.0: 복사하고 F3으로 코드 옆에 띄워 두기"와 "MyCapture 6.0: Copy, press F3, keep it next to your code"입니다. 아래는 그 전까지 쓴 핀 중심 30초 트레일러의 기록입니다. 언어별 30초 1920×1080 60fps MP4(약 9MB) 두 영상은 장면, 키 입력, 음악이 같고 앱 화면과 예시 문의 페이지의 언어가 다릅니다. 4.4.0부터 썸네일은 어두운 코드 편집기 위에 밝은 핀이 뜬 22.333초 프레임입니다(4K 원본을 1.10배로 키워 1920×1080으로 자름, 가운데 재생 단추 자리에 핵심 내용 없음). 파일은 `artifacts/promo-2026-10-18/v2/MyCapture-trailer-thumbnail-v3-1920x1080.png`와 `v2-en/MyCapture-trailer-thumbnail-en-v3-1920x1080.png`이고, 고른 근거는 같은 폴더의 `thumb-440/`에 있습니다. 이전 썸네일(19.02초, 밝은 양식 위 검은 가림막)은 Store 재생 단추에 가려 판독되지 않았습니다. 자막 파일은 사용하지 않습니다. 핀 중심 30초 구성(Ctrl+C·F3 사양 표 핀 → 보면서 코딩 → 구문 핀 원문 붙여넣기 → 클릭 허용·Shift+F3 숨기기 → 캡처 후 F3)은 `docs/store/trailer-pin-storyboard.md`에 있습니다.
- **16:9 Super hero art**: 3840×2160 PNG, 두 언어 공통. 제품 이름과 앱 화면 없이 로고만 넣은 기존 이미지를 사용하며, 트레일러를 목록 맨 위에 재생하도록 지정합니다.
- **시스템 요구 사항**: Windows 10 버전 22H2(빌드 19045) 이상, x64. ARM64 PC의 x64 에뮬레이션은 Windows 11(빌드 22000) 이상

## 한국어 (ko-KR)

### 짧은 소개

윈도우용 무료 화면 캡처(캡쳐)·화면 고정·이미지 번역 프로그램입니다. 캡처한 화면이나 엑셀 표·코드를 다른 창 위에 핀으로 고정하고 원문을 다시 복사합니다. 이미지 속 글자 복사(OCR)와 한국어·영어 번역, 영역 녹화·GIF 내보내기를 지원합니다. 광고와 계정 없이 쓰며, 캡처·글자 인식·번역은 이 PC 안에서 처리합니다.

### 설명

MyCapture는 윈도우용 무료 화면 캡처(캡쳐)·화면 고정·이미지 번역 프로그램입니다. 엑셀 표와 코드, 캡처한 화면을 다른 창 위에 핀(F3)으로 띄워 두고 원문을 다시 복사하며, 이미지 속 한국어·영어 글자 복사(OCR)와 양방향 번역을 이 PC 안에서 처리합니다. 영역 녹화(MP4, 시스템 소리 선택)와 GIF 내보내기도 한 프로그램에서 지원합니다.

핀:

- 엑셀 범위는 엑셀이 클립보드에 넣는 그림을 그대로 써서 글꼴·채우기·테두리가 시트와 같게 보입니다. 셀 값은 탭 구분 원문으로 함께 보관합니다.
- 색 정보를 함께 복사하는 에디터나 웹 페이지에서 가져온 코드는 색과 들여쓰기를 유지합니다. 웹 페이지나 Word에서 복사한 글은 제목·굵게·목록을 살려 표시하고, 그 밖의 텍스트는 글자 그대로 그립니다.
- 핀의 원문을 다시 복사해 에디터나 시트에 그대로 붙여 넣습니다. 캡처한 화면을 띄운 이미지 핀에서는 이 PC에서 인식한 한국어·영어 글자를 복사합니다.
- 반투명(20–100%)으로 두거나 뒤 창 클릭을 허용하면 핀 아래 창에서 계속 입력합니다. 확대·축소는 10–800%입니다.
- 앱을 끄고 다시 실행하면 열려 있던 핀이 다시 뜹니다. 닫은 핀은 최근 20개까지 내용·배율·불투명도·위치 그대로 다시 엽니다.
- 핀은 작업 표시줄과 Alt+Tab 목록에 나타나지 않습니다.

단축키와 메뉴:

- F3: 클립보드를 핀으로 띄우기. 엑셀·에디터에서 Ctrl+C 뒤에 누르면 복사한 표·코드가 핀이 되고, 에디터의 입력 위치는 그대로 남습니다.
- Shift+F3: 핀 모두 숨기기·보이기
- Ctrl+Shift+C: 영역 캡처. 캡처가 클립보드에 복사되므로 이어서 F3을 누르면 핀이 됩니다.
- Ctrl+Shift+X: 영역 녹화 시작·끝
- 핀에서 Ctrl+C 또는 Ctrl+더블클릭: 원문 복사(이미지 핀은 인식한 글자)
- 핀에서 Ctrl+휠: 불투명도, 휠: 확대·축소, 드래그: 이동
- 핀 오른쪽 클릭 메뉴: 뒤 창 클릭 허용, 원문 텍스트 복사, 닫은 핀 다시 열기, 저장
- 트레이 메뉴: 클립보드를 핀으로 띄우기, 핀 모두 숨기기·보이기, 모든 핀 클릭 허용 해제, 닫은 핀 다시 열기
- 이미지 편집기에서 Ctrl+Shift+R: 자동 가리기

참고) 전역 단축키 네 개는 새로 설치했을 때의 기본값이며 설정에서 바꿉니다. 다른 프로그램이 F3을 이미 쓰고 있으면 실행할 때 알려 줍니다.

텍스트 복사는 캡처한 이미지나 이미지 핀의 한국어·영어를 PC에서 인식해 클립보드에 복사합니다. 표는 CSV·Markdown·탭 구분 형식으로 복사합니다.

번역은 이미지 핀과 글자 인식 결과의 한국어와 영어를 이 PC 안에서 서로 옮깁니다. 번역 모델은 처음 쓸 때 한 번 내려받습니다.

라이브러리는 창 제목과 이미지 속 글자로 지난 캡처를 찾으며, 폴더로 정리하고 폴더나 ZIP으로 내보냅니다. 새로 설치하면 보관 기간 제한이 없고, 폴더 밖 항목이 1,000개를 넘을 때만 오래된 항목부터 정리합니다. 차지하는 용량으로는 지우지 않습니다. 보관으로 표시하거나 폴더에 넣은 항목은 자동 정리에서 제외합니다.

영역·창·전체 화면·지연·스크롤 캡처를 지원합니다. 스크롤 캡처는 한 번에 화면 120장, 세로 32,760픽셀, 256MB까지 이어 붙이고, 한도에 닿으면 거기까지 이어 붙인 이미지를 엽니다. 영역 녹화는 MP4로 저장하며 시스템 소리도 함께 담을 수 있습니다(기본값은 꺼짐). 영상 편집기에서 구간을 자르고 텍스트를 넣은 뒤 MP4나 GIF로 내보냅니다.

공유하기 전에는 이미지 편집기에서 화살표, 텍스트, 단계 번호를 넣고 블러나 모자이크로 일부를 가립니다. 자동 가리기는 인식한 글자에서 이메일, 국내 전화번호, 카드번호, 주민등록번호, IPv4 주소와 지원 형식의 API 키·토큰을 찾아 가립니다. 주석과 가림막은 비파괴 레이어로 남아 나중에 수정합니다.

광고와 계정이 없고 회사 업무에도 무료로 씁니다. 캡처, 편집, 글자 인식, 번역, 녹화는 모두 이 PC 안에서 처리합니다. 소스 코드는 GitHub에 MIT 라이선스로 공개되어 있습니다.

한국어·영어 인터페이스, 키보드 조작과 스크린 리더 접근성을 지원합니다. 테마는 Windows 설정 따르기·밝게·어둡게·고대비의 네 가지입니다.

지원 환경: Windows 11, Windows 10 버전 22H2(x64). ARM64 PC에서는 Windows 11이 필요합니다. Windows 10에서는 녹화 중 노란 테두리가 보일 수 있으며, 녹화 결과에는 포함되지 않습니다.

### 기능 목록

- 복사한 표·코드와 캡처한 화면을 다른 창 위에 핀으로 띄우기(F3)
- 엑셀 범위 핀: 시트에서 보던 모양 그대로 표시, 셀 값은 탭 구분 원문으로 보관
- 코드 핀: 에디터와 웹 페이지의 색과 들여쓰기 유지, 원문 그대로 다시 복사
- 글 핀: 웹·Word에서 복사한 제목·굵게·목록·표 유지
- 핀 불투명도 20–100%, 뒤 창 클릭 허용, 확대·축소 10–800%
- 다음 실행 때 열린 핀 다시 띄우기, 최근 닫은 핀 20개까지 다시 열기
- 캡처와 이미지 핀의 한국어·영어 글자 복사, 표는 CSV·Markdown·탭 구분으로 복사
- 이미지 핀과 글자 인식 결과의 한국어·영어 번역(이 PC에서 처리)
- 라이브러리: 창 제목·이미지 속 글자 검색, 폴더 정리, 보관, 폴더·ZIP 내보내기
- 영역·창·전체 화면·지연 캡처, 스크롤 캡처(최대 화면 120장, 세로 32,760픽셀)
- 영역 녹화(MP4, 시스템 소리 선택), 구간 자르기·텍스트 넣기, MP4·GIF 내보내기
- 공유 전 정리: 화살표·텍스트·단계 번호·블러·모자이크, 이메일·카드번호·토큰 자동 가리기
- 광고·계정 없음, 캡처·글자 인식은 이 PC에서 처리, MIT 라이선스 소스 공개
- 한국어·영어, Windows 설정 따르기·밝게·어둡게·고대비 테마, 키보드·스크린 리더 접근성

### 스크린샷 캡션

스크린샷 순서대로 넣습니다. 장마다 200자 이하입니다.

1. 엑셀에서 Ctrl+C, F3으로 레지스터 표를 띄워 두고 코드를 쓰는 화면입니다. 표는 엑셀에서 보던 모양 그대로이고, 셀 값은 원문으로 함께 보관됩니다. Ctrl+휠로 반투명하게 둡니다.
2. 자주 쓰는 #if·#define 구문을 Ctrl+C, F3으로 띄워 두고, 핀을 Ctrl+더블클릭해 원문을 에디터에 붙여 넣은 모습입니다. 핀은 에디터 색과 들여쓰기를 유지합니다.
3. 뒤 창 클릭을 허용한 핀입니다. 핀이 떠 있는 자리에서도 아래 터미널을 클릭해 입력합니다. 핀의 오른쪽 클릭 메뉴에서 켜고, Shift+F3을 두 번 누르면 해제됩니다.
4. Ctrl+Shift+C로 캡처하면 클립보드에 복사되고, F3을 누르면 그 캡처가 핀이 됩니다. 웹 API 문서의 매개변수 표를 코드 옆에 띄운 모습입니다.
5. 데이터시트를 캡처한 이미지 핀에서 Ctrl+더블클릭으로 글자를 복사해 에디터에 붙여 넣은 모습입니다. 한국어·영어 글자를 이 PC에서 인식합니다.
6. Shift+F3으로 핀을 모두 숨기거나 다시 보이고, 트레이 메뉴에서 최근 닫은 핀을 위치·배율·불투명도 그대로 다시 엽니다.
7. 이미지 속 오류 문구와 창 제목으로 라이브러리를 검색합니다.
8. 공유하기 전에 단계 번호와 화살표를 넣고, 이메일·토큰·카드번호를 Ctrl+Shift+R로 가린 화면입니다.
9. 영역·창·전체 화면 캡처, 클립보드 복사, 이미지 속 글자 복사는 Windows 캡처 도구와 같습니다. 영역 녹화에는 시스템 소리도 담을 수 있습니다. 여기에 원문을 보관하는 표·코드 핀, 반투명·클릭 허용 핀, 닫은 핀 다시 열기, 스크롤 캡처가 더해집니다.

### 이 버전의 새로운 기능 (7.1.0)

입력 한도는 1,500자입니다. Store의 7.0.0에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 웹 페이지, Word, 메신저에서 복사한 글이 제목, 굵게, 글자색, 목록, 표를 살린 핀이 됩니다. 어두운 화면에서 복사한 글은 어두운 핀이 됩니다.
- 웹 페이지에서 복사한 코드가 그 페이지의 색과 줄바꿈을 그대로 유지합니다.
- 서식이 있는 핀을 Ctrl+C로 복사해 Word나 메일에 붙여 넣으면 서식이 남습니다.
- 글 핀은 읽기 좋은 글꼴로, 코드와 터미널 출력은 고정폭 글꼴로 표시합니다. 한글 낱말이 줄 끝에서 끊기지 않습니다.
- Markdown 핀에서 file_name 같은 이름과 경로가 깨지지 않습니다. 주석이 붙은 명령과 변경 비교(diff)는 줄과 칸을 그대로 둡니다.
- 짧은 글과 Markdown은 내용 크기에 맞춰 핀을 띄웁니다. 열이 많은 표는 숫자가 쪼개지지 않게 핀을 넓힙니다.
- 숫자가 네모에 든 번호 이모지가 있는 글을 핀으로 띄울 때 앱이 종료될 수 있던 문제를 고쳤습니다.
- 맥에서 만든 파일 이름의 한글이 자음과 모음으로 흩어지지 않습니다.
- 화살표, 글자, 단계 번호가 밝은 화면과 어두운 화면에서 모두 또렷합니다.
- 형광펜은 글자를 덮지 않고 바탕만 물들입니다. 색은 연필과 따로 기억합니다.
- 방금 그린 표시를 선택 점선과 손잡이가 가리지 않습니다.
- 스크롤 캡처가 옆 메뉴, 떠 있는 단추, 움직이는 광고가 있는 웹 페이지와 Windows 설정 같은 창도 끝까지 이어 붙입니다. 따라 내려오는 머리글과 메뉴는 한 번만 들어가고, 늦게 뜨는 그림은 기다렸다가 담습니다.
- 확대한 화면(125%, 150% 등)을 캡처하면 글자와 선의 기본 크기도 그 배율에 맞춥니다.
- GIF의 바탕색을 화면과 같은 색으로 저장합니다. 이전에는 바탕에 점 무늬가 보였습니다.
- 자동 시작이 꺼져 있으면 캡처 카드에서 한 번만 묻습니다. Windows 설정에서 켠 자동 시작이 앱 설정을 바꿀 때 꺼지던 문제를 고쳤습니다.
- 문의 창과 설정에서 메일로 문의할 수 있습니다.

### 이 버전의 새로운 기능 (7.0.0)

입력 한도는 1,500자입니다. Store의 6.6.0에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 캡처 저장 폴더를 바꾸거나 설정을 초기화해도 라이브러리 목록을 잃지 않습니다. 이전 버전에서 사라진 캡처도 처음 시작할 때 목록으로 돌아옵니다.
- 녹화에 컴퓨터에서 나는 소리를 담을 수 있습니다. 기본값은 꺼짐이며 마이크는 녹음하지 않습니다.
- 녹화 단추를 누른 순간부터 녹화하고, 앱이나 PC가 꺼져도 그때까지 녹화한 영상을 남깁니다.
- 선택 화면에서 F3을 누르면 저장을 기다리지 않고 핀이 바로 나타납니다.
- 방향키와 Shift만으로 캡처 영역을 지정하고, 앞서 캡처한 영역을 다시 불러옵니다.
- 화면 아래에 고정된 막대가 있어도 스크롤 캡처를 이어 붙입니다.
- 복사해서 띄운 핀과 다중 영역·연속 캡처에도 출처를 남깁니다. Excel에서는 캡처할 때 보이던 시트와 셀로 돌아갑니다.
- 확대해 둔 글·코드·표 핀은 다시 시작해도 선명하고, 모두 닫은 핀은 한 번에 다시 엽니다.
- 편집기는 긴 캡처를 폭에 맞춰 열고, 새로 쓴 글을 Esc로 마치며, 이미지를 WebP로 내보냅니다.
- 큰 화면과 긴 캡처의 작은 글자, 빈칸이 많은 표를 더 정확하게 읽습니다.
- 편집하지 않은 녹화는 원본 그대로 내보내고, GIF를 1280px이나 원본 크기로 만들 수 있습니다.
- Windows의 텍스트 크기를 설정과 라이브러리에 반영하고, 한글 입력 상태에서도 한 글자 단축키가 동작합니다.

### 이 버전의 새로운 기능 (6.0.0)

입력 한도는 1,500자입니다. Store의 5.5.0에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 캡처 결과 카드의 주 단추가 핀이 되고, 핀·편집·복사를 나란히 둡니다. 라이브러리와 저장은 더보기 메뉴로 옮겼습니다.
- 카드 미리 보기가 캡처의 원래 비율을 지키고, 닫기 단추가 그림을 가리지 않습니다.
- 캡처 선택 화면의 강조 테두리가 창 사이를 부드럽게 따라가고, 캡처될 내용 바깥에 그려집니다.
- 선택 화면 도구 막대를 종류·캡처 방식·옵션의 세 묶음으로 나누고, 입력을 받기까지의 시간을 줄였습니다.
- 스크롤 캡처 도중에도 Esc로 취소할 수 있습니다.
- 핀이 뜰 때 내용이 처음부터 제자리에 보이고, 핀 막대는 큰 핀에서도 핀 바깥에 둡니다.
- 편집기 캔버스의 테두리를 없애고, 결과 명령을 저장·복사하고 닫기·핀·더보기 순서로 정리했습니다.
- 라이브러리는 검색을 먼저 두고, 항목을 고르면 핀·복사·편집이 나옵니다.
- 설정 창을 평면으로 바꾸고 이름·값·설명 열로 맞췄습니다.
- 동영상 편집기의 세부 항목과 GIF 내보내기를 결과를 먼저 보는 순서로 바꿨습니다.
- 첫 실행에서 복사한 자료를 F3으로 실제 핀으로 띄워 봅니다. 전체 연습은 주제를 골라 시작합니다.
- 밝은 테마를 어두운 테마와 같은 기준으로 다듬고, 모든 화면의 글자·간격·단추 크기를 맞췄습니다.
- 편집기·핀·라이브러리의 메모리 사용량을 줄였습니다.

### 이 버전의 새로운 기능 (5.5.0)

입력 한도는 1,500자입니다. Store의 5.4.1에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 스크롤 캡처와 지연 캡처를 선택 화면에서 캡처 방식으로 고릅니다. 누르면 캡처가 꺼지던 문제를 고쳤습니다.
- 색상 복사가 스포이드 방식이 되고, 돋보기에 색 이름도 보여 줍니다.
- 띄워 둔 핀이 프로그램을 다시 켤 때 마지막 상태 그대로 돌아옵니다.
- 핀 막대의 아이콘 배치를 종류마다 같게 맞추고, 투명도 대신 텍스트 복사를 넣었습니다.
- 편집기에 지우개를 더하고, 도구 포인터를 작게·고른 색으로 그립니다.
- 편집기에서 이미지를 넣을 때 라이브러리의 캡처를 고릅니다.
- 캡처 결과 카드가 작업 표시줄 위 오른쪽 아래에 뜹니다.
- 라이브러리의 선택한 항목 판이 늘 보이고, 접은 상태를 기억합니다.
- 라이브러리가 차지하는 용량 때문에 캡처를 지우지 않습니다. 자동 정리는 보관 기간과 항목 수로만 합니다.
- PDF로 만들 때 고른 이미지의 쪽을 미리 보고, 순서를 끌어서 바꿉니다.
- GIF 공유 목표 크기의 결과가 목표보다 반드시 작게 나옵니다.
- 번역이 실패하면 어느 단계에서 멈췄는지 알려 주고, 열리지 않는 모델은 다시 설치합니다.
- 설정 파일이 손상됐을 때 캡처 자동 삭제가 켜지던 문제를 고쳤습니다.

### 이 버전의 새로운 기능 (5.4.1)

입력 한도는 1,500자입니다. Store의 5.4.0에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 핀을 확대·축소하는 움직임 도중 테두리를 끌면 크기 조절 대신 이동하던 문제를 고쳤습니다.
- 출처 아이콘 캐시를 정리하는 동안 다른 앱의 출처 아이콘이 늦게 뜨던 문제를 고쳤습니다.
- QR 코드와 바코드 판독이 쓰는 메모리를 줄였습니다.

### 이 버전의 새로운 기능 (5.4.0)

입력 한도는 1,500자입니다. Store의 5.3.1에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 선택 화면에서 휠로 창 안의 UI 요소를 골라 캡처합니다.
- F로 자유형 영역을 캡처합니다.
- 그림 핀에서 F2로 글자를 끌어 골라 복사합니다.
- 핀을 접고, 끌 때 가장자리와 다른 핀에 붙입니다.
- 핀 확대·축소가 부드럽게 바뀌고 100%에서 한 번 멈춥니다.
- 핀 복사가 텍스트와 이미지 중 무엇을 넣었는지 표시합니다.
- 핀 번역이 제자리에서 전환 효과와 함께 바뀝니다. 번역문 글자 크기와, 맞는 번역을 버리던 문제를 고쳤습니다.
- 번역 모델 내려받기의 진행과 실패 이유를 보여 주고, 취소할 수 있습니다.
- 글자 인식이 QR 코드와 바코드의 내용도 읽습니다.
- 출처 열기가 캡처한 문서와 주소를 그대로 열고, 출처 앱 아이콘을 보여 줍니다.
- 캡처를 Windows 연결 프로그램으로 엽니다.
- PDF로 만들 때 이미지 순서를 바꾸고 일부를 뺍니다.
- 편집기 워터마크가 바탕에 스미게 표시됩니다.
- 설정에서 켜면 그림 핀이 메모리를 덜 씁니다.
- 설치 파일 크기를 줄였습니다.
- 녹화 영역 선택을 Esc로 취소하지 못하던 문제와, 배율이 다른 모니터 사이를 넘을 때 단축키 안내판 크기가 틀어지던 문제를 고쳤습니다.

### 이 버전의 새로운 기능 (5.3.1)

입력 한도는 1,500자입니다. Store의 5.3.0에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 다시 시작할 때 복원된 그림 핀, 닫았다 다시 연 그림 핀, 복사한 그림을 띄운 핀에서 그림 복사와 저장이 실패하던 문제를 고쳤습니다.
- 같은 핀 때문에 열린 핀 저장이 실패하거나, 닫은 핀이 닫은 핀 목록에 남지 않던 문제를 고쳤습니다.

### 이 버전의 새로운 기능 (5.3.0)

입력 한도는 1,500자입니다. Store의 5.1.0에서 바뀐 내용을 담았습니다. 아래 항목을 Store에 입력합니다.

- 캡처 선택 화면이 더 빨리 뜨고 키보드·마우스 입력을 더 빨리 받습니다. 닫은 뒤 남는 메모리도 줄었습니다.
- 여러 캡처를 휴지통으로 옮기고 되돌리는 시간이 줄었습니다. 라이브러리 미리 보기·복사·저장의 화면 대기도 줄였습니다.
- 스크롤 캡처의 반복 무늬 처리를 개선했습니다. 녹화 검증이 잠시 실패해도 완성된 영상과 복구 정보를 보존하며, 녹화 도움말이 영상에 찍히지 않습니다. 녹화 영역의 고정 크기가 버튼을 놓을 때 바뀌던 문제를 고쳤습니다.
- 글상자 입력 중에도 외곽선을 표시하고, 밝거나 어두운 바탕에서 입력 위치가 보이도록 고쳤습니다.
- VS Code에서 복사한 Markdown 문서를 핀으로 표시합니다. Mermaid 도표도 보입니다.
- 정확 모드의 표 인식과 긴 문장 번역을 고치고, 문자 인식 대기 중 CPU 사용량을 줄였습니다.
- 오류 창에서 보고할 내용을 골라 보냅니다. 예기치 않은 종료는 다음 실행 때 알립니다.
- 새로 설치하면 핵심 단축키를 지정하고 첫 실행 때 알립니다.
- 화면의 정렬·잘림·포커스 표시와 입력란 바깥 클릭을 고쳤습니다.

### 이 버전의 새로운 기능 (5.1.0)

입력 한도는 1,500자입니다. Store에는 5.0.0이 게시되어 있습니다. 그래서 5.1.0 줄 아래에 5.0.1에서 바뀐 점을 둡니다. 5.0.1을 Store에 먼저 냈다면 마지막 줄은 지웁니다.

- 편집기 포인터가 도구마다 달라집니다. 도형은 회색 바탕에서도 보이는 십자, 펜은 연필입니다.
- 펜과 형광펜은 그리기 전에 실제 굵기를 획 색 원으로 보입니다. `[`와 `]`로 굵기를 14단계로 바꿉니다.
- 형광펜 굵기를 펜과 따로 기억합니다.
- 사용자 지정 색상 입력칸이 편집기 창 안에 열립니다. 바깥을 누르면 닫히기만 하고 그리기는 시작하지 않습니다.
- 라이브러리에서 카드를 고른 채 창 폭을 바꾸면 고른 카드와 포커스를 잃던 문제를 고쳤습니다.
- 라이브러리, 저장, 문자 인식이 하는 일을 줄였습니다. 1,000개 항목 라이브러리를 한 번 저장하는 CPU 시간이 절반으로 줄었습니다.
- 인식 품질 ‘정확’이 기울어진 글자의 위치를 바르게 잡습니다.
- 모델을 받다가 네트워크가 멈추면 계속 기다리던 문제를 고쳤습니다.
- Windows 10에서 녹화 제어창과 캡처 카드의 배경이 투명해지던 문제를 고쳤습니다. 125% 같은 배율에서는 카드 끌기와 동영상 타임라인 글자 문제를 고쳤습니다.
- 사용법 영상을 지금 화면으로 다시 만들었습니다.
- 인식 품질 ‘정확’으로 문자를 인식한 뒤 메모리를 1 GB 넘게 계속 차지하던 문제를 고쳤습니다(5.0.1).

### 검색어

화면 캡처, 캡쳐, 스크린샷, 화면 고정 핀, 클립보드 핀, 텍스트 추출 OCR, 이미지 번역

Partner Center 한도: 7개 검색어, 검색어당 40자 이하, 전체 고유 단어 21개 이하. 위 목록은 검색어 7개, 고유 단어 12개(화면, 캡처, 캡쳐, 스크린샷, 고정, 핀, 클립보드, 텍스트, 추출, OCR, 이미지, 번역)입니다. 쉼표로 검색어를 나눈 뒤 공백으로 단어를 나누어 중복을 제외했습니다. 2026-10-21에는 캡처 일반명을 빼고 핀·표·코드 단어('항상 위에 고정', '이미지 띄우기', '표 띄우기', '코드 띄우기')로 바꿨지만, 2026-11-10 측정에서 그 단어들로는 상위 120개 안에 나오지 않았습니다. 그래서 '화면 고정 핀'과 '클립보드 핀'은 남기고 나머지 자리를 사람들이 실제로 치는 낱말로 바꿨습니다. '캡쳐'는 '캡처'의 흔한 표기라 따로 넣었습니다. Store 정책 10.1.3은 검색어에 가격 단어와 다른 제품 이름을 금지하므로 '무료', '엑셀', '캡처 도구'(Windows 캡처 도구의 한국어 제품명)는 넣지 않습니다.

## English (en-US)

### Short description

A free Windows screenshot and pin-to-screen tool. Pin captures, Excel tables and code above other windows and copy their original text back. Copy and translate text in images (OCR) on this PC. No ads or account.

### Description

MyCapture is a free Windows screenshot, pin-to-screen and image translation tool. Pin captures, Excel tables and code above your other windows with F3 and copy their original text back. Text in images is recognized (OCR) and translated between Korean and English on this PC. Region recording to MP4, with system audio if you turn it on, and GIF export are included.

Pins:

- Excel ranges use the picture Excel puts on the clipboard, so fonts, fills and borders look as they do in the sheet. Cell values are kept as tab-separated text.
- Code copied from a web page, or from an editor that includes colors, keeps its colors and indentation. Text copied from a web page or Word keeps its headings, bold text and lists. Other text is drawn as plain text.
- Copy a pin's original text back into the editor or the sheet. Image pins copy Korean and English text recognized on this PC.
- Translucent (20–100%) and click-through pins let you keep typing in the window underneath. Zoom from 10 to 800%.
- Pins open when you quit come back at the next launch. Up to 20 recently closed pins reopen with their content, zoom, opacity and position.
- Pins stay out of the taskbar and the Alt+Tab list.

Shortcuts and menus:

- F3: pin the clipboard. After Ctrl+C in Excel or your editor, the copied table or code becomes a pin and your cursor stays in the editor.
- Shift+F3: hide or show all pins
- Ctrl+Shift+C: capture a region. The capture goes to the clipboard, so F3 pins it.
- Ctrl+Shift+X: start or stop region recording
- Ctrl+C or Ctrl+double-click on a pin: copy the original text (recognized text for an image pin)
- On a pin: Ctrl+wheel for opacity, wheel to zoom, drag to move
- Pin right-click menu: Click through to windows behind, Copy original text, Reopen closed pin, Save
- Tray menu: Pin clipboard, Hide or show all pins, Turn off click through on all pins, Reopen closed pin
- Ctrl+Shift+R in the image editor: Auto-redact

Note: the four global shortcuts are the defaults for new installations; change them in Settings. If another app already uses F3, MyCapture tells you at startup.

Copy text recognizes Korean and English in captures and image pins on this PC. Tables can be copied as CSV, Markdown or tab-separated text.

Translate turns Korean and English text in image pins and OCR results into the other language on this PC. The translation model is downloaded once, the first time you use it.

Search the library by window title or by text inside images. Organize items into folders and export to a folder or ZIP. New installations keep items with no time limit; automatic cleanup removes the oldest items outside folders only after they pass 1,000 items, never because of the space they take up. Items marked Keep or stored in folders are never cleaned up automatically.

Capture a region, window or full screen, or use delayed and scrolling capture. Scrolling capture joins up to 120 screens, 32,760 pixels in height or 256 MB, and opens what it has joined when it reaches a limit. Record a region to MP4, with system audio if you turn it on, trim it, add text and export MP4 or GIF.

Before you share, add arrows, text and step numbers in the image editor, and blur or mosaic parts of the image. Auto-redact finds email addresses, Korean phone numbers, payment card numbers, Korean resident registration numbers, IPv4 addresses, and supported API key and token formats in recognized text and covers them. Annotations and covers stay on editable, non-destructive layers.

There are no ads and no account, and MyCapture is free for work use too. Capture, editing, text recognition and recording all run on this PC. The source code is published on GitHub under the MIT License.

The interface supports Korean and English, keyboard access and screen readers. Four theme choices are available: follow Windows, light, dark and high contrast.

Requirements: Windows 11 or Windows 10 version 22H2 (x64). ARM64 PCs need Windows 11. On Windows 10, a yellow border may appear during recording; it is not included in the recording.

### Features

- Pin copied tables, code and captures above other windows (F3)
- Excel range pins: shown as they look in the sheet, cell values kept as tab-separated text
- Code pins: the colors and indentation of the editor or web page, original text copied back
- Text pins: headings, bold text, lists and tables copied from web pages and Word
- Pin opacity from 20 to 100%, click-through, zoom from 10 to 800%
- Open pins return at the next launch; reopen up to 20 recently closed pins
- Copy Korean and English text from captures and image pins; copy tables as CSV, Markdown or tab-separated text
- Translate Korean and English text in image pins and OCR results on this PC
- Library search by window title or image text, folders, Keep, and folder or ZIP export
- Region, window, full screen and delayed capture; scrolling capture up to 120 screens or 32,760 pixels high
- Region recording to MP4 with optional system audio; trim, add text, export MP4 or GIF
- Before sharing: arrows, text, step numbers, blur, mosaic and Auto-redact for emails, card numbers and tokens
- No ads or account; capture and text recognition stay on this PC; MIT-licensed source code
- Korean and English; follow Windows, light, dark or high contrast themes; keyboard and screen reader access

### Screenshot captions

Enter them in screenshot order. Each caption is 200 characters or fewer.

1. Ctrl+C in Excel, then F3: a register table pinned above the code, as it looks in the sheet, with the cell values kept as text. Ctrl+wheel makes it translucent.
2. An #if/#define snippet pinned with Ctrl+C and F3 keeps the editor's colors. Ctrl+double-click copies the original text, pasted here into a new file.
3. A click-through pin. Click and type in the terminal underneath it. Turn it on from the pin's right-click menu; press Shift+F3 twice to turn it off.
4. Ctrl+Shift+C copies a capture to the clipboard and F3 pins it: here, an API parameter table next to the code.
5. Ctrl+double-click a pinned datasheet capture to copy its text, then paste it into the editor. Korean and English text is recognized on this PC.
6. Shift+F3 hides or shows all pins, and the tray menu reopens a closed pin with its position, zoom and opacity.
7. Library search finds an error message inside an image. Window titles are searchable too.
8. Step numbers and an arrow added before sharing, with an email address, token and card number covered by Ctrl+Shift+R.
9. Like Snipping Tool, MyCapture captures, copies to the clipboard, extracts text and records with system audio. It adds table and code pins with original text, click-through pins and scrolling capture.

### What's new in this version (7.1.0)

Limit: 1,500 characters. Covers changes since the Store version, 7.0.0. Enter the lines below in the Store.

- Text copied from a web page, Word or a messenger becomes a pin with its headings, bold text, colors, lists and tables. Text copied from a dark page gets a dark pin.
- Code copied from a web page keeps the colors and line breaks of that page.
- Ctrl+C on a formatted pin keeps the formatting in Word or a mail.
- Text pins use a font made for reading. Code and terminal output keep a fixed-width one.
- Markdown pins keep names such as file_name and paths as written. Commented commands and diffs keep their lines.
- Short text and Markdown pins fit their content, and wide tables get a wider pin.
- Fixed a crash when pinning text with boxed number emoji.
- Korean file names from a Mac show whole syllables.
- Arrows, text and step numbers are clear on both light and dark screens.
- The highlighter tints the background without covering the text, and keeps its own color.
- The selection outline and its handles no longer cover what you just drew.
- Scrolling capture joins web pages with side menus, floating buttons and moving ads, and windows such as Settings. Fixed headers appear once.
- On displays scaled to 125%, 150% and so on, new text and lines start at a matching size.
- GIFs keep the screen's background color, without the earlier dot pattern.
- If MyCapture does not start with Windows, the capture card asks once. Changing a setting no longer turns off startup that you turned on in Windows.
- Send questions by mail from the Contact support window or from Settings.

### What's new in this version (7.0.0)

Limit: 1,500 characters. Covers changes since the Store version, 6.6.0. Enter the lines below in the Store.

- Changing the capture folder or resetting settings no longer empties the library. Captures that disappeared in an earlier version return the first time the app starts.
- Recordings can include the sound your computer plays. It is off by default, and the microphone is never recorded.
- Recording starts the moment you press the button, and what was recorded so far is kept if the app or PC shuts down.
- F3 on the capture selector pins right away, without waiting for the save.
- Set a capture region with the arrow keys and Shift alone, and bring back earlier regions.
- Scrolling capture keeps stitching pages that have a fixed bar at the bottom.
- Pins from copied content and multi-region or repeated captures keep their source. Excel sources return to the sheet and cells you were viewing.
- Enlarged text, code and table pins stay sharp after a restart, and pins you closed together reopen together.
- The editor opens long captures at full width, finishes new text with Esc, and exports WebP.
- Small text on large screens and tables with many empty cells are read more accurately.
- Unedited recordings export as the original file, and GIFs can be 1280 px or original size.
- Settings and the library follow the Windows text size, and single-letter shortcuts work with a Korean keyboard layout active.

### What's new in this version (6.0.0)

Limit: 1,500 characters. Covers changes since the Store version, 5.5.0. Enter the lines below in the Store.

- The capture card's main button is now Pin, with Pin, Edit and Copy side by side. Library and Save moved to the More menu.
- The card preview keeps the capture's proportions, and the close button no longer covers the picture.
- On the capture selector, the highlight glides between windows and is drawn outside what will be captured.
- The selector toolbar is grouped into kind, capture mode and options, and the selector accepts input sooner.
- Cancel a scrolling capture with Esc while it runs.
- A new pin appears in place at once, and the pin bar stays outside even large pins.
- The editor canvas has no frame, and the result commands read Save, Copy and close, Pin, More.
- The library puts search first, and selecting items shows Pin, Copy and Edit.
- Settings use a flat layout with aligned label, value and description columns.
- The video editor details and GIF export now show the result first.
- On first run, pin something you copied with F3. The full practice starts by picking a topic.
- The light theme gets the same finish as the dark theme, with one set of text, spacing and button sizes across every window.
- The editor, pins and the library use less memory.

### What's new in this version (5.5.0)

Limit: 1,500 characters. Covers changes since the Store version, 5.4.1. Enter the lines below in the Store.

- Pick scrolling capture and delayed capture as modes on the capture selector. Fixed the selector closing when they were pressed.
- Copy colour works like an eyedropper, and the magnifier shows the colour's name.
- Pins you left open come back as they were when the program starts again.
- The pin bar keeps one icon layout for every kind of pin, and replaces opacity with copy text.
- The editor has an eraser, and tool pointers are smaller and drawn in the chosen colour.
- Insert an image in the editor from your library.
- The capture card appears above the notification area, in the bottom right corner.
- The library's selected item pane stays visible and remembers being collapsed.
- The library no longer deletes captures because of the space they take. Cleanup follows only the retention period and the item count.
- When making a PDF, preview the page of the image you pick and drag to reorder.
- A GIF made for a share size is now always smaller than that size.
- A failed translation says which step stopped, and a model that will not open is reinstalled.
- Fixed capture expiry turning on when the settings file was damaged.

### What's new in this version (5.4.1)

Limit: 1,500 characters. Covers changes since the Store version, 5.4.0. Enter the lines below in the Store.

- Fixed dragging a pin's edge during the zoom motion moving the pin instead of resizing it.
- Fixed source app icons appearing late while the source icon cache was being cleaned up.
- Reduced the memory used when reading QR codes and barcodes.

### What's new in this version (5.4.0)

Limit: 1,500 characters. Covers changes since the Store version, 5.3.1. Enter the lines below in the Store.

- Pick a UI element inside a window with the mouse wheel on the capture selector.
- Capture a freeform region with F.
- Press F2 on a picture pin to select text by dragging and copy it.
- Collapse pins, and snap them to edges and other pins while dragging.
- Pin zoom changes smoothly and pauses once at 100%.
- Copying a pin now says whether it copied text and an image, or an image only.
- Pin translation changes in place with a transition. Fixed the size of translated text and correct translations being discarded.
- The translation model download shows progress, can be cancelled, and explains failures.
- Text recognition also reads QR codes and barcodes.
- Open source opens the captured document or address itself, and source app icons are shown.
- Open a capture with a Windows associated app.
- When making a PDF, reorder the images and leave some out.
- The editor watermark now blends into the page.
- Turn on a setting to make picture pins use less memory.
- The installation package is smaller.
- Fixed Esc not cancelling recording region selection, and the shortcut guide being sized wrong when crossing between monitors with different scaling.

### What's new in this version (5.3.1)

Limit: 1,500 characters. Covers changes since the Store version, 5.3.0. Enter the lines below in the Store.

- Fixed copying and saving the picture failing on picture pins that were restored at startup, reopened after closing, or made from a copied picture.
- Fixed the open-pin session failing to save, and closed pins missing from the closed-pin list, because of the same pins.

### What's new in this version (5.3.0)

Limit: 1,500 characters. Covers changes since the Store version, 5.1.0. Enter the lines below in the Store.

- The capture selector appears and accepts keyboard and mouse input sooner, with less memory left in use after it closes.
- Moving captures to the Recycle Bin and restoring them is faster. Library previews, copying and saving cause less waiting.
- Improved scrolling capture on repeated patterns. Completed recordings and recovery data survive temporary validation failures. Recording tooltips stay out of the video. A fixed recording size no longer changes when you release the mouse button.
- Text boxes show outlines while you type, with a caret visible on light and dark backgrounds.
- Markdown copied from VS Code opens as a document pin, including Mermaid diagrams.
- Improved Accurate table recognition, fixed long-text translation and reduced CPU use while OCR is idle.
- Choose what to send from the error dialog. The app notifies you of unexpected exits at the next launch.
- New installations assign the core shortcuts and explain them at first launch.
- Fixed alignment, clipping, focus indicators and clicks outside text fields.

### What's new in this version (5.1.0)

Limit: 1,500 characters. The Store has 5.0.0, so the 5.0.1 change follows the 5.1.0 lines. Remove the last line if 5.0.1 goes to the Store first.

- The editor pointer now matches the tool: a crosshair that stays visible on gray for shapes, and a pencil for the pen.
- The pen and highlighter show their real width as a dot in the stroke color before you draw. Press [ and ] to step the width through 14 sizes.
- The highlighter remembers its own width, separate from the pen.
- The custom color box opens inside the editor window. Clicking outside it closes the box without starting a stroke.
- Fixed the library losing the selected card and keyboard focus when you resize its window.
- The library, saving and text recognition do less work. Saving a 1,000-item library takes half the CPU time.
- Accurate recognition places tilted text correctly.
- Fixed a model download that waited forever when the network stopped.
- Fixed transparent backgrounds on the recording controls and capture card on Windows 10. At display scales such as 125%, fixed dragging the card and the video timeline text.
- The how-to videos are remade with the current screens.
- Fixed MyCapture keeping more than 1 GB of memory after Accurate text recognition (5.0.1).

### Search terms

screenshot, screen capture, pin to screen, pin clipboard, OCR copy text, translate image, scrolling screenshot

Partner Center limits: 7 terms, 40 characters per term, and 21 unique words in total. This list has 7 terms and 12 unique words (screenshot, screen, capture, pin, to, clipboard, OCR, copy, text, translate, image, scrolling), counted by splitting terms at commas and words at spaces, then removing duplicates without regard to case. On 2026-10-21 the generic capture terms were replaced with pin, table and code terms, but in the 2026-11-10 measurement MyCapture was outside the top 100 US results for "pin to screen", "screen capture", "screenshot" and "OCR" alike. The list now keeps the two pin terms and uses the remaining slots for words people type. Store policy 10.1.3 does not allow pricing terms or other products' titles in search terms, so "free", "Excel" and "snipping tool alternative" are not used.

## 제출 옵션: 제한 기능 사용 사유

Partner Center의 Submission options > Restricted capabilities에 영어로 입력합니다.

> **runFullTrust**: MyCapture is a Win32 desktop screen capture tool built with .NET and WPF. Full trust is required to capture the screen with GDI, register user-configurable global shortcuts with RegisterHotKey, show a notification-area icon, record screen regions with Media Foundation, run on-device OCR, and read the address of the browser page being captured through UI Automation. The app installs no drivers or services, never elevates, and keeps captures on the user's PC.

## 인증 참고 사항 (Notes for certification)

Partner Center 제품 단위의 Additional Testing Information(인증 참고)에 붙여 넣습니다. 2026-10-20 현재 그 칸에는 4.4.0과 맞지 않는 'F3 pin clipboard content' 문구가 남아 있습니다. 아래 문구는 F3·Shift+F3이 새 설치 기본값인 4.5.0 패키지 기준이며, 4.5.0 제출에서 바꿉니다.

> MyCapture runs in the notification area. The first-run screen lets the user start a capture or skip to the library. On new installations, Ctrl+Shift+C captures a region, Ctrl+Shift+X starts or stops region recording, F3 pins clipboard content and Shift+F3 hides or shows all pins. The library shortcut is unassigned; existing installations retain their saved shortcuts. To try a pin, copy cells in a spreadsheet or text in an editor and press F3 (Pin clipboard is also in the tray menu). Ctrl+C or Ctrl+double-click on a pin copies its original text (recognized text for an image pin). Ctrl+Shift+R runs Auto-redact inside the image editor. A new installation copies each capture to the clipboard and shows the quick-access card by default. Alt+Q or a click moves focus to the card; its C/E/P/S/T keys then work.
>
> Capture, editing, recording and OCR run on the PC. Automatic network access is limited to downloading missing OCR model files and a daily update check through the Microsoft Store APIs, which the user can turn off in Settings > About. The optional GitHub image attachment requires the user's own GitHub account. The package's startup task is disabled at install. The first-run screen offers launch at sign-in with its checkbox selected, and the user can clear it there or change it later in Settings > General.
>
> Updates are delivered through the Microsoft Store. Settings > About lets the user check for and install Store package updates through the Store APIs, with consent before installation. After at least 5 successful captures and 1 day of use, the Store package offers one inline review invitation when the user returns to the app. It calls StoreContext.RequestRateAndReviewAppAsync only after the user chooses Review. Settings > About also offers a manual review link. The app reads the Windows Print Screen keyboard setting only to show guidance and never changes it.
