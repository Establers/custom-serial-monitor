# Serial Monitor v1.7.5 보안 점검

2026-12-13 KST에 Windows x64 배포본과 소스 `5c3e75e3e0bb1cfacad120f4ae61122807385cd6`을 점검했습니다.
**회사 PC 도입은 보류를 권장합니다.** 내장 런타임을 교체한 배포본으로 다시 검사하고, 게시자 서명과 데이터 보관 방식을 사내 보안 담당자와 검토하세요.

## 검사한 파일과 Microsoft Defender 결과

| 파일 | SHA-256 |
| --- | --- |
| `SerialMonitorSetup.exe` | `E3647AE825B8F338E44E5F74404C86E1B04544B72AC1984B0E38977C1A5B322D` |
| `SerialMonitorPortable.zip` | `5A8D2848FCF18770EA363C2EE88ED36C3D9235B1B8B588932DD2D3BF1B7697E9` |
| `SerialMonitorPlugin.zip` | `F699EDC2C09A8CFDB543A28CC44F1AF133389C2251BA9C422703CA41954CB4A7` |
| `SerialMonitorSkills.zip` | `D237EB983E7DBE9B52C761F031D3D761EF30D6EB444A18C8537880E049200304` |

- 네 파일의 SHA-256은 동봉된 체크섬과 GitHub v1.7.5 자산 메타데이터의 값과 일치했습니다. 해시는 파일이 같은지 확인하는 데 쓰입니다. 게시자 신원은 별도로 확인해야 합니다.
- [Microsoft Defender 사용자 지정 검사](https://learn.microsoft.com/en-us/defender-endpoint/command-line-arguments-microsoft-defender-antivirus)로 배포 폴더, 해당 커밋의 소스 ZIP, 압축을 푼 소스·포터블·플러그인·스킬을 검사했습니다. 모두 **위협 미탐지**, 종료 코드 0입니다. 엔진은 `1.1.26110.6`, 보안 인텔리전스는 `1.465.60.0`이었습니다.
- 설치 파일, GUI, CLI, 포트 진단 실행 파일은 `Get-AuthenticodeSignature`에서 `NotSigned`였습니다. [설치 설정](../installer/SerialMonitor.iss)은 기본적으로 사용자 권한으로 설치하며 포터블 폴더를 사용합니다.
- 설치 파일은 실행하지 않았습니다. 전체 PC 검사, 실행 중 네트워크 캡처, 사내 보안 제품의 허용 여부는 점검 범위에 포함되지 않습니다.

## 우선 조치할 내장 런타임

포터블의 `SerialMonitor.WinUI.runtimeconfig.json`과 포트 진단 도구의 런타임 설정에서 .NET **8.0.27**을 확인했습니다.
[.NET 8 지원](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)은 2026-11-10에 종료됐습니다.
[자체 포함 배포](https://learn.microsoft.com/en-us/dotnet/core/deploying/#self-contained-deployment)에서는 PC의 .NET을 업데이트해도 앱에 포함된 런타임은 그대로입니다.
지원 중인 .NET LTS의 최신 보안 패치로 앱과 도구를 다시 빌드하고, 새 설치 파일과 포터블을 모두 재검사하세요.

솔루션 복원 검사만으로는 이 런타임이 보고되지 않았습니다. 배포본의 `SerialMonitor.WinUI.deps.json`에서 `runtimepack.` 접두사를 뺀
`Microsoft.NETCore.App.Runtime.win-x64` 8.0.27을 [NuGet 취약점 데이터](https://api.nuget.org/v3/vulnerabilities/index.json)의 버전 범위와 대조했습니다.
[심각도 기준](https://learn.microsoft.com/en-us/nuget/api/vulnerability-info)에 따라 중복을 뺀 **보안 공지 19건**을 확인했습니다. 앱에서 각 취약점이 발생하는 조건을 충족하는지는 확인하지 않았습니다.

<details>
<summary>런타임 보안 공지 19건 보기</summary>

| 심각도 | 해당 공지 |
| --- | --- |
| 높음 16건 | [CVE-2026-47302](https://github.com/advisories/GHSA-cvvh-rhrc-wg4q) · [CVE-2026-50524](https://github.com/advisories/GHSA-w7cw-xp7h-6j5j) · [CVE-2026-50528](https://github.com/advisories/GHSA-qvw7-jm5c-6hqw) · [CVE-2026-50651](https://github.com/advisories/GHSA-wp74-jgxh-gv4q) · [CVE-2026-58280](https://github.com/advisories/GHSA-mc4q-93x5-f6hj) · [CVE-2026-62898](https://github.com/advisories/GHSA-c494-m2fq-59mx) · [CVE-2026-62901](https://github.com/advisories/GHSA-m93f-wj8c-rp8p) · [CVE-2026-69651](https://github.com/advisories/GHSA-3rxq-g8rj-r2cf) · [CVE-2026-70197](https://github.com/advisories/GHSA-4mpw-cpwj-hxxj) · [CVE-2026-96233](https://github.com/advisories/GHSA-87vj-4hqv-22p9) · [CVE-2026-114151](https://github.com/advisories/GHSA-fpxj-5c99-g7vj) · [CVE-2026-114152](https://github.com/advisories/GHSA-xf35-v9jh-g65w) · [CVE-2026-114158](https://github.com/advisories/GHSA-r8h3-p8p6-ggp7) · [CVE-2026-114159](https://github.com/advisories/GHSA-3cgx-w6gm-fqrx) · [CVE-2026-118745](https://github.com/advisories/GHSA-x8x8-p968-x646) · [GHSA-p3jp-9v83-76w9](https://github.com/advisories/GHSA-p3jp-9v83-76w9) |
| 보통 3건 | [CVE-2026-45491](https://github.com/advisories/GHSA-7q4v-2mr6-5gpx) · [CVE-2026-50659](https://github.com/advisories/GHSA-74jp-vm22-8q8x) · [CVE-2026-66822](https://github.com/advisories/GHSA-wxxw-5cvc-53j7) |

</details>

## 라이브러리 출처와 서명

[WinUI 프로젝트](../SerialMonitor.WinUI/SerialMonitor.WinUI.csproj)의 직접 참조 4개와 하위 패키지 19개에는 복원 시 NuGet 취약점 경고가 없었습니다.
솔루션 9개 프로젝트에서 중복을 뺀 패키지 144개와 별도로 검사한 런타임·Windows SDK 참조 팩 2개 모두 `dotnet nuget verify --all`로 NuGet.org 저장소 서명을 확인했습니다.
포터블의 EXE·DLL 467개 중 자체 빌드 파일 8개를 제외한 459개의 SHA-256이 검증한 패키지 안의 파일과 일치했습니다. Windows App SDK에 포함된 x64 MSIX 내부 파일도 대조했습니다.

| 구성 요소 | 확인 결과와 권장 조치 |
| --- | --- |
| Microsoft 계열 17개 | Microsoft 작성자 서명도 확인했습니다. 직접 참조는 Windows App SDK `1.8.260508005`, Windows SDK BuildTools `10.0.28000.1839`, System.Text.Encoding.CodePages `8.0.0`입니다. [Windows App SDK 지원 표](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/release-channels)에 기재된 1.8 지원 종료일도 지났으므로 지원 버전으로 이전하세요. |
| [RJCP.SerialPortStream 3.0.5](https://www.nuget.org/packages/RJCP.SerialPortStream/3.0.5)과 하위 패키지 5개 | [Jason Curl의 시리얼 라이브러리](https://github.com/jcurl/RJCP.DLL.SerialPortStream)입니다. 6개 모두 NuGet 패키지에는 저장소 서명만 있었습니다. 포터블의 DLL은 패키지와 일치했지만 이 PC에서는 Authenticode 인증서 체인이 신뢰된 루트로 연결되지 않았습니다. 사내 게시자 신뢰 정책을 확인하세요. |
| WebView2와 터미널 | WebView2 SDK `1.0.3179.45`를 사용합니다. 대상 PC의 Edge WebView2 Runtime의 업데이트 상태는 별도로 확인하세요. 동봉한 JS·CSS 4개는 줄바꿈을 통일하면 npm의 `@xterm/xterm@6.0.0`, `@xterm/addon-fit@0.11.0`, `@xterm/addon-search@0.16.0`과 일치했습니다. 점검일 GitHub Advisory Database에서 이 세 패키지에 해당하는 공지는 조회되지 않았습니다. |
| 테스트 프로젝트 | Core.Tests와 WinUI.Tests에서 [System.Net.Http](https://github.com/advisories/GHSA-7jgj-8wvc-jh57), [System.Text.RegularExpressions](https://github.com/advisories/GHSA-cmhx-cq75-c4mj), WinUI.Tests의 Windows x64 복원에서 System.Private.Uri에 경고가 나왔습니다. URI 관련 공지는 [높음 1](https://github.com/advisories/GHSA-5f2m-466j-3848) · [높음 2](https://github.com/advisories/GHSA-xhfc-gr8f-ffwc) · [보통](https://github.com/advisories/GHSA-x5qj-9vmx-7g6g)입니다. 모두 하위 패키지 `4.3.0`이며 앱의 해당 버전 패키지로 배포되지는 않습니다. 테스트 의존성도 갱신하세요. |

## 회사 데이터 취급

- **저장 위치** — [파일 로그](logging.md)를 꺼도 `%LOCALAPPDATA%\SerialMonitor` 아래에 프로필과 명령(`profiles`), 시퀀스 결과(`sequence-runs`), 이벤트 전후 기록(`event-context`), [자동화 캡처](ai_control.md)(`automation\captures`)가 남을 수 있습니다. 프로필은 JSON이며 캡처는 앱 종료 후에도 남습니다. 비밀번호나 키를 명령으로 저장하지 말고 내보낸 파일과 사용자 지정 로그 폴더에도 사내 보관·삭제 기준을 적용하세요.
- **자동화 권한** — GUI는 시작할 때 [자동화 서버](../SerialMonitor.WinUI/ViewModels/MainViewModel.Automation.cs)를 엽니다. [Named Pipe](../SerialMonitor.Core/Automation/AutomationPipe.cs)는 현재 사용자로 제한하지만 같은 계정의 다른 프로그램도 장치 명령을 보내거나 RX를 수집할 수 있습니다. 공유 계정을 피하고 승인된 AI 도구에도 필요한 데이터만 전달하세요.
- **외부 통신** — 코드상 [업데이트 확인](../SerialMonitor.WinUI/Services/UpdateService.cs)은 사용자가 실행하면 `api.github.com`에 HTTPS GET을 보내고 요청 한도에 걸리면 `establers.github.io`를 사용합니다. 이 요청에는 시리얼 로그를 넣지 않습니다. 외부 AI 서비스로 전달되는 내용은 사용하는 클라이언트 설정과 정책에 따라 달라집니다.

## 다시 확인하는 방법

받은 파일이 있는 폴더에서 PowerShell로 해시를 대조하고 Windows 보안에서 해당 폴더와 압축을 푼 폴더를 사용자 지정 검사하세요. 해시가 다르거나 보안 제품이 차단하면 실행을 중단하세요.

```powershell
Get-FileHash -Algorithm SHA256 -Path .\SerialMonitorSetup.exe, .\SerialMonitorPortable.zip
Get-AuthenticodeSignature -FilePath .\SerialMonitorSetup.exe
```

개발자는 저장소 루트에서 아래 명령으로 직접·하위 패키지를 확인하세요. 배포할 때는 위 절차에 따라 **실제 포함된 런타임**도 별도로 대조하세요.

```powershell
$sln = 'SerialMonitor.WinUI\SerialMonitor.WinUI.sln'
dotnet restore $sln --no-http-cache --source https://api.nuget.org/v3/index.json -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low
dotnet list $sln package --no-restore --vulnerable --include-transitive --source https://api.nuget.org/v3/index.json
```
