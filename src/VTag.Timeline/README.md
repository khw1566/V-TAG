# A파트 · 프로젝트 시간과 분석 범위

`VTag.Timeline`은 .NET 10 라이브러리다. 입력은 카메라와 영상의 메타데이터이며 외부 패키지 의존성은 없다. 모든 시간 구간은 시작을 포함하고 종료를 제외한다.

## 모듈 연결

| 소비 작업 | 연결할 API와 데이터 |
| --- | --- |
| B · 영상 입출력 | `VTag.Media.FrameReference`의 `MediaId`, `StreamIndex`, `Pts`, `TimeBase.Numerator`, `TimeBase.Denominator`를 타임라인 입력에 전달한다. `Recording`에는 PTS 앵커에 해당하는 촬영 시작 시각과 녹화 종료 시각을 입력한다. `GetPtsBoundary`로 원본 PTS 경계를 계산해 `IVideoMedia.ReadFramesAsync`에 전달한다. |
| E/G · 저장과 실행 | `ProjectTimeline.PlanAnalysis`에 대상 카메라와 보정된 실행 기간, 절대 일시 제외와 반복 제외를 전달한다. 실행과 함께 입력 옵션, 프로젝트 시간대, `CorrectionVersion`을 기록한다. `HasTargets`가 false이면 대기열에 등록하지 않는다. `Targets`의 원본 구간이 실제 디코딩 범위이며 `TargetDuration`이 영상 처리 진행률의 분모다. |
| F/H · 화면 | `ProjectRange`로 전체 기간, `GetRecordingDates`와 `GetDateView`로 날짜별 녹화 범위를 읽는다. `GetDateRanges`는 프로젝트 시간대의 날짜를 절대 구간으로 변환한다. `ClockCorrections.GetProjectTime`은 저장된 원본 프레임의 태그 표시 시각을 계산한다. `TimelineSegment.GetRecordedTime`으로 지정 구간 안의 프로젝트 시각을 원본 시각으로 되돌린다. 표시 시각의 시간대 변환에는 `ProjectTimeline.TimeZone`을 사용한다. |

## 경계 규칙

- 카메라 기본값보다 파일별 보정을 우선하며, 적용 기간 안에서는 기간별 보정이 우선한다. 기간은 기록된 촬영 시간축에서 정하고 같은 카메라의 기간별 규칙은 서로 겹칠 수 없다. 보정 이력과 실행 재개에는 해당 버전의 설정을 다시 전달한다.
- 요일별 반복 제외는 시작일의 요일을 기준으로 한다. 자정을 넘는 규칙은 다음 날 종료 시각까지 적용한다. 서머타임으로 반복되는 현지 시각은 두 번 모두 적용하며 건너뛴 현지 시각에는 영상 시간이 생기지 않는다.
- 녹화 범위와 공백은 카메라별 보정 시간축의 구간 합집합으로 계산한다. 제외 상태는 녹화 영상과 제외 조건이 겹치는 곳에 표시한다. 날짜 보기는 겹치는 원본을 모두 반환한다. 같은 카메라의 겹친 부분은 보정 시작이 빠른 구간에 배정한다. 시작이 같으면 미디어 ID, 스트림 인덱스, 원본 시작 순으로 배정한다. 나머지 영상 시간은 해당 원본에서 이어서 분석한다.
- 실행 요청과 제외 경계에서 분석 대상 구간을 자른다. 후속 워커는 제외나 녹화 공백을 가로질러 추적을 이어가지 않도록 각 대상의 원본 및 보정 구간 경계를 사용한다. 체크포인트 분할은 워커가 적용한다.

## 검증

프로젝트 루트에서 실행한다.

```powershell
dotnet run --project tests/VTag.Timeline.Checks -c Release
```

검증 프로그램은 합성 메타데이터로 원본 PTS, 시각 보정, 자정, 녹화 공백, 겹치는 제외 조건과 원본, 서머타임, 빈 범위를 확인한다.
