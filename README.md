# BlinkCam

Windows 화면 녹화·캡처 도구입니다. 전체 화면, 창, 영역, 카메라, 오디오를 한 화면에서 고르고, 녹화 중에 화면 위에 그림을 그릴 수 있습니다.

- 5가지 대상: 전체 화면 · 창 선택 · 영역 · 카메라 · 오디오
- 시스템 소리와 마이크를 함께 녹음하고 볼륨을 따로 조절합니다.
- 녹화 파일 목록에서 정렬·검색(한글 초성 포함)하고 저장 폴더를 바로 엽니다.
- 설정은 `%LOCALAPPDATA%\BlinkCam`에 저장됩니다.

## 만들기

.NET 10 SDK와 Windows가 필요합니다.

```powershell
dotnet build src\BlinkCam\BlinkCam.csproj -c Release
```

녹화는 FFmpeg를 별도 프로세스로 실행합니다. `ffmpeg.exe`를 앱과 같은 폴더에 두거나 `PATH`에 넣어 주세요. FFmpeg는 이 저장소에 들어 있지 않습니다.

## 상태

개인이 만들어 쓰는 도구입니다. 실제 화면 녹화·캡처, 시선 마우스 입력, 혼합 DPI 환경은 아직 충분히 확인하지 못했습니다. 문제가 있으면 이슈로 남겨 주세요.

## 라이선스

[GPL-3.0](LICENSE). 함께 배포하는 제3자 구성요소(FFmpeg, NAudio, .NET)의 고지는 [`src/BlinkCam/licenses`](src/BlinkCam/licenses/THIRD-PARTY-NOTICES.txt)에 있습니다. FFmpeg 소스는 https://ffmpeg.org/download.html 에서 받을 수 있습니다.
