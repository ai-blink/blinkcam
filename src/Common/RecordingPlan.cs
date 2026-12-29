namespace CaptureCommon;

internal enum PickerClick { Ignore, Select, Cancel }

/// <summary>이번 녹화에 시스템 소리를 담을지와, 담지 못할 때 보여 줄 이유.</summary>
internal sealed record SystemAudioChoice(bool Use, string? EndpointId, string? Notice, string? ShortNotice);

/// <summary>화면·장치 없이 판단할 수 있는 녹화 규칙. 시험에서 그대로 부른다.</summary>
internal static class RecordingPlan
{
    /// <summary>소리가 다른 입력과 함께 들어가면 모두 같은 기준 시각을 쓴다. 따로 0초를 잡으면 장치가 열리는 시간만큼 어긋난다.</summary>
    public static bool NeedsSharedClock(bool systemAudio, bool visualInput, int microphones, bool audioOnly) =>
        systemAudio || visualInput || microphones > (audioOnly ? 1 : 0);

    /// <summary>창 캡처 입력. gfxcapture는 첫 프레임을 0초로 삼으므로, 기준 시각을 함께 쓸 때는 첫 프레임이 실제로 나온 시각만큼 민다.</summary>
    public static string WindowSource(string capture, string fps, bool sharedClock) =>
        capture + (sharedClock ? ",setpts='PTS+if(eq(N,0),st(0,RTCTIME/1000000-__BLINKCAM_CLOCK__),ld(0))/TB'" : "") + $",hwdownload,format=bgra,fps={fps}";

    /// <summary>
    /// MP4·M4A를 1초 조각으로 바로 디스크에 쓴다. 기본 방식은 색인을 끝에만 써서 비정상 종료 때 전체를 잃는다.
    /// hybrid_fragmented(FFmpeg 7.1 이상)는 정상 종료 때 일반 MP4로 바뀐다. 더 오래된 FFmpeg는 조각 형식으로 남긴다.
    /// </summary>
    public static string[] ContainerArguments(string extension, bool hybridSupported) =>
        extension is "mp4" or "m4a"
            ? new[] { "-movflags", hybridSupported ? "+hybrid_fragmented+delay_moov" : "+frag_keyframe+empty_moov+default_base_moof+delay_moov",
                "-use_editlist", "1", "-frag_duration", "1000000", "-flush_packets", "1" }
            : Array.Empty<string>();

    /// <param name="activeIds">연결된 재생 장치. 아직 모르면 null이며, 이때는 요청을 그대로 따른다.</param>
    public static SystemAudioChoice ChooseSystemAudio(bool requested, string? endpointId, IReadOnlyCollection<string>? activeIds)
    {
        if (!requested) return new(false, null, null, null);
        if (activeIds is null) return new(true, endpointId, null, null);
        if (activeIds.Count == 0) return new(false, null, "재생 장치가 없어 시스템 소리를 담지 못합니다", "시스템 소리 없음");
        if (endpointId is not null && !activeIds.Contains(endpointId))
            return new(false, null, "선택한 재생 장치가 연결되지 않아 시스템 소리를 담지 못합니다. 설정 > 소리에서 다시 고르세요", "시스템 소리 없음");
        return new(true, endpointId, null, null);
    }

    /// <summary>창 고르기 중 클릭 판정. 취소 단추가 아래 창보다 먼저다.</summary>
    public static PickerClick Classify(bool overCancel, bool overWindow) =>
        overCancel ? PickerClick.Cancel : overWindow ? PickerClick.Select : PickerClick.Ignore;
}
