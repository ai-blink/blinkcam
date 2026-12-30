# BlinkCam

Windows 화면 녹화·캡처 도구입니다. 전체 화면, 창, 영역, 카메라, 오디오를 한 화면에서 고르고, 녹화 중에 화면 위에 그림을 그릴 수 있습니다.

- 5가지 대상: 전체 화면 · 창 선택 · 영역 · 카메라 · 오디오
- 시스템 소리와 마이크를 함께 녹음하고 볼륨을 따로 조절합니다.
- 녹화 파일 목록에서 정렬·검색(한글 초성 포함)하고 저장 폴더를 바로 엽니다.
- 설정은 `%LOCALAPPDATA%\BlinkCam`에 저장됩니다.

## FFmpeg 준비하기

녹화와 캡처에는 무료 프로그램 FFmpeg가 필요합니다. BlinkCam에는 들어 있지 않으므로 처음 한 번만 따로 받아 주세요.

1. BlinkCam을 엽니다. FFmpeg가 없으면 녹화 단추 위에 안내가 나옵니다.
2. «내려받기 쪽 열기»를 누릅니다. 브라우저에서 [FFmpeg 공식 내려받기 쪽](https://ffmpeg.org/download.html)이 열립니다.
3. Windows 그림을 누르고 «Windows builds from gyan.dev»를 누릅니다.
4. «release builds» 아래에서 `ffmpeg-release-essentials.zip`을 받습니다.
5. 받은 파일을 오른쪽 단추로 누르고 «압축 풀기»를 고릅니다.
6. BlinkCam에서 «파일 고르기»를 누르고, 압축을 푼 폴더의 `bin` 안에 있는 `ffmpeg.exe`를 고릅니다.

고른 위치는 저장되므로 다음부터는 바로 녹화할 수 있습니다. 고른 뒤에는 그 폴더를 옮기거나 지우지 마세요. 옮겼다면 «파일 고르기»로 다시 고르면 됩니다.

BlinkCam은 앱 폴더, 고른 파일, `PATH` 순서로 `ffmpeg.exe`를 찾습니다. 앞의 것에 필요한 기능이 빠져 있으면 기능이 더 많은 것을 씁니다. 창 녹화는 FFmpeg 8 이상을 권합니다. 0.1.0에 들어 있던 `ffmpeg.exe`가 앱 폴더에 남아 있으면 그대로 쓸 수 있습니다.

## 만들기

.NET 10 SDK와 Windows가 필요합니다.

```powershell
dotnet build src\BlinkCam\BlinkCam.csproj -c Release
```

녹화는 FFmpeg를 별도 프로세스로 실행합니다. FFmpeg는 이 저장소와 배포 파일에 들어 있지 않으며, 게시할 때 섞여 들어가면 빌드가 멈춥니다.

## 상태

개인이 만들어 쓰는 도구입니다. 실제 화면 녹화·캡처, 시선 마우스 입력, 혼합 DPI 환경은 아직 충분히 확인하지 못했습니다. 문제가 있으면 이슈로 남겨 주세요.

## 라이선스

[GPL-3.0](LICENSE). 함께 배포하는 제3자 구성요소(NAudio, .NET)의 고지는 [`src/BlinkCam/licenses`](src/BlinkCam/licenses/THIRD-PARTY-NOTICES.txt)에 있습니다. FFmpeg는 함께 배포하지 않으며, 사용자가 받은 FFmpeg에는 그 배포본의 라이선스가 적용됩니다.
