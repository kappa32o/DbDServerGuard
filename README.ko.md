<p align="right"><a href="README.md">日本語</a> ・ <a href="README.en.md">English</a></p>

# DbDServerGuard

Dead by Daylight에서 한국 서버(서울: `ap-northeast-2`)에 더 쉽게 연결되도록 돕는 Windows용 도구입니다. 로비에서 실제 접속 서버와 핑도 확인할 수 있습니다.

<p align="center">
  <a href="https://github.com/kappa32o/DbDServerGuard/releases/latest/download/DbDServerGuard-win-x64.zip"><img src="docs/images/download-windows.ko.svg" alt="Windows용 다운로드" width="340"></a><br>
  <sub>Windows 10 / 11(64비트) · 무료 · 약 100 MB</sub>
</p>

DbD는 매칭 전에 각 지역 서버(GameLift)까지의 핑을 측정합니다. 이 도구는 `hosts` 파일을 바꿔 선택한 지역만 측정할 수 있게 합니다. 문제가 있을 때는 자가 진단 기능으로 확인할 수 있습니다.

> **주의**: 이 도구는 Behaviour Interactive와 관계없는 비공식 도구입니다. 게임 이용 약관에서 허용되는지는 확인되지 않았으며, 사용에 따른 책임은 사용자에게 있습니다.

## 주요 기능

- **원클릭 서버 전환**: "서울만", "서울+도쿄(인원 적을 때)", "모두 해제"를 클릭 한 번으로 바꿀 수 있습니다. 경기 서버와의 UDP 통신은 차단하지 않습니다.
- **접속 서버 감지와 로비 핑 오버레이**: Windows ETW로 UDP 7777–7820 통신을 모니터링하여 접속 리전과 추정 핑을 표시합니다. 지정하지 않은 해외 서버이거나 핑이 높으면 경기 시작 전에 경고합니다.
- **판정 기준 자동 조정**: 시작할 때 서울과 도쿄의 핑을 측정해, 일본 서버로 판정하는 기준을 회선에 맞게 조정합니다(기본 35 ms 이상).
- **매치 기록**: 4분 이상 진행된 경기를 자동으로 기록하고 지정 리전 접속률을 집계합니다. 기록은 PC에만 저장됩니다.
- **Dead by Queue 연동**: 리전별 가동 상태와 서울 서버의 살인마/생존자 대기 시간을 표시합니다.
- **DbD 실행 시 접속 모드 확인**(기본 ON): DbD를 실행하면 접속 모드를 고르는 창이 뜹니다.
- **DbD 종료 시 자동 해제**(기본 ON): DbD를 종료하면 `hosts`를 자동으로 원래대로 되돌립니다.
- **일반 권한으로 실행**: 화면은 일반 권한으로 동작하고, `hosts` 변경과 모니터링만 Windows 서비스(`LocalSystem`)가 처리합니다.

## 시스템 요구 사항

| 항목 | 요구 사항 |
|---|---|
| **OS** | Windows 10(64비트, 버전 1607 이상) 또는 Windows 11(64비트). 32비트, ARM64, S 모드, macOS, Linux, 콘솔 게임기는 지원하지 않음 |
| **추가 프로그램** | 불필요(.NET 10 런타임 포함, Npcap / WinPcap 불필요) |
| **권한** | 초기 설정, 업데이트, 제거 시에만 관리자 권한(UAC 승인) 필요 |
| **디스크 여유 공간** | 약 300 MB 이상 |
| **지원하는 PC판 DbD** | Steam, Epic Games Store, Microsoft Store / Xbox PC 앱 |
| **네트워크** | IPv4 인터넷 연결, OS 기본 `hosts` 이름 확인이 활성화되어 있을 것 |
| **화면 설정(선택)** | 로비 오버레이를 게임 위에 표시하려면 DbD를 "테두리 없는 창" 또는 "창" 모드로 설정 |

- **보안 프로그램**: `hosts` 파일 보호 기능이 켜져 있으면 예외 설정이 필요할 수 있습니다.
- **VPN·ExitLag 등**: 함께 사용하면 지역 판정과 추정 핑이 실제와 다를 수 있습니다.

### 외부 통신 대상

- `https://ip-ranges.amazonaws.com`: AWS 공식 IP 목록
- `https://freeipapi.com` / `https://ipwho.is` / `https://get.geojs.io`: 접속 서버 IP의 지역 확인
- `https://api.deadbyqueue.com`: 리전 가동 상태와 대기 시간
- `https://github.com`: 새 버전 확인(시작할 때와 24시간마다, 설정에서 끌 수 있음)과 업데이트 다운로드
- UDP 53(`1.1.1.1` / `8.8.8.8`), UDP 7770: 시작할 때의 회선 측정

앱의 "의견 보내기"는 브라우저에서 접수 페이지를 엽니다. 앱은 버전 정보만 전달합니다.

## 의견·오류 보내기

앱 탭 오른쪽의 "의견 보내기"에서 보낼 수 있습니다. GitHub 계정이 있으면 [Issues](https://github.com/kappa32o/DbDServerGuard/issues/new?template=request.ko.yml)에도 쓸 수 있습니다. Issues는 누구나 볼 수 있으므로 IP 주소나 개인 정보는 쓰지 마세요.

받은 의견은 이름과 연락처를 빼고 요약하여 [의견 목록](https://github.com/kappa32o/DbDServerGuard/issues?q=is%3Aissue%20sort%3Areactions-%2B1-desc)에 공개합니다. 라벨(접수, 검토 중, 진행 중, 완료, 보류)로 현재 상태를 알 수 있습니다.

원하는 의견의 첫 글에 👍를 눌러 투표할 수 있습니다(GitHub 계정 필요). 목록은 👍가 많은 순서로 정렬됩니다. 반영된 의견은 [변경 기록](CHANGELOG.md)(일본어)에 적습니다.

코드 변경(풀 리퀘스트)은 받지 않습니다. 자세한 내용은 [의견 안내](CONTRIBUTING.ko.md)를 봐 주세요. 취약점은 공개된 곳에 쓰지 말고 [이 방법](SECURITY.ko.md)으로 알려 주세요.

## 시작하기

1. [zip을 다운로드](https://github.com/kappa32o/DbDServerGuard/releases/latest/download/DbDServerGuard-win-x64.zip)한 뒤 마우스 오른쪽 버튼으로 눌러 "압축 풀기"를 선택합니다. 압축을 푼 폴더의 `DbDServerGuard.exe`를 실행합니다. 코드 서명이 없어 Windows 경고가 나타날 수 있습니다.
2. 안내 창에서 "설정하고 시작"을 누르고 UAC를 승인합니다. 관리자 승인은 처음에만 필요합니다.
3. DbD를 실행한 뒤 접속 모드를 선택합니다.

**앱을 완전히 종료하거나, 서비스를 중지하거나, PC를 다시 시작해도 `hosts` 설정은 원래대로 돌아가지 않습니다.** 되돌리려면 "모두 해제"를 누르세요. 앱이 실행 중이면 DbD를 종료할 때 자동으로 해제됩니다(기본 ON).

## 언어 변경

Windows 표시 언어가 한국어이면 처음 실행할 때 한국어로 시작합니다. 언어는 "설정·진단" 탭에서 바꿀 수 있습니다. 언어를 바꾸면 앱이 다시 시작되고, 직접 바꾸지 않은 우선 지역은 그 언어의 지역(한국어: 서울, 일본어: 도쿄)으로 바뀝니다.

## 소스에서 빌드

Windows 10 / 11(x64)과 .NET 10 SDK가 필요합니다.

```powershell
dotnet build DbDServerGuard.sln -c Release
dotnet run --project tests\DbDServerGuard.Tests\DbDServerGuard.Tests.csproj -c Release
```

설계 문서는 [docs](docs/)에 있습니다(일본어).

## 이용 조건

앱은 무료로 사용할 수 있습니다. 소스 코드의 저작권은 kappa32o에게 있으며, 수정과 재배포는 허용하지 않습니다(GitHub 서비스 약관에서 허용하는 범위는 제외).
