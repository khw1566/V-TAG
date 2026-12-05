# 단일 영상 분석 워커

.NET 10 SDK와 PATH에 등록된 `ffmpeg`, `ffprobe`가 필요하다. 분석 워커는 로컬 SQLite DB를 사용한다. 모델은 [VTag.Inference의 CPU 모델 계약](../VTag.Inference/README.md)을 따른다.

## 실행

다음 예를 `request.json`에 저장하고 영상 경로, 모델 경로, 촬영 시작 시각과 분석 기간을 지정한다. 상대 경로는 JSON 파일이 있는 디렉터리를 기준으로 해석한다. `recordedStart`는 영상 스트림의 시작 PTS에 해당하는 촬영 시각이다. `requestedRange`와 `excludedRanges`는 보정 후 시각이며 시작을 포함하고 종료를 제외한다. 반복 제외는 `timeZoneId`의 현지 시각을 사용한다.

```json
{
  "videoPath": "recording.mp4",
  "modelPath": "detector.onnx",
  "cameraId": "gate",
  "modelVersion": "detector-v1",
  "recordedStart": "2026-12-01T09:00:00+09:00",
  "clockVersion": "gate-offset-v1",
  "clockOffset": "00:00:02",
  "timeZoneId": "Korea Standard Time",
  "requestedRange": {
    "start": "2026-12-01T09:00:02+09:00",
    "end": "2026-12-01T09:05:02+09:00"
  },
  "excludedRanges": [
    { "start": "2026-12-01T09:02:00+09:00", "end": "2026-12-01T09:02:10+09:00" }
  ],
  "recurringExclusions": [{ "start": "22:00:00", "end": "06:00:00" }],
  "tracking": {
    "lines": [{ "id": "gate-line", "start": { "x": 320, "y": 0 }, "end": { "x": 320, "y": 360 } }]
  }
}
```

```powershell
dotnet build src/VTag.Worker
dotnet run --no-build --project src/VTag.Worker -- enqueue project.db request.json
dotnet run --no-build --project src/VTag.Worker -- run project.db
dotnet run --no-build --project src/VTag.Worker -- status project.db
```

`enqueue`는 등록한 작업 ID를 출력한다. `run`은 대기 상태의 작업을 소진하면 종료한다. 강제 종료 뒤 `run`을 다시 실행하면 DB의 첫 미완료 구간부터 진행한다. `Paused` 또는 `WaitingForInput` 작업은 원인을 처리한 뒤 `resume project.db <작업 ID>`와 `run project.db`를 차례로 실행한다. 상태와 실패 사유는 `status`에서 확인한다.

기본 처리 구간은 60초다. 필요에 따라 `segmentDuration`을 30~120초 사이의 TimeSpan 문자열로 지정한다. `modelWidth`와 `modelHeight`는 기본 640이며 모델 입력 크기에 맞춘다. 계수선과 관심 구역은 원본 픽셀 좌표를 사용한다. 워커에 직접 연결할 때는 `CpuAnalysisJob.CreateAsync`로 대기열 항목을 만들고 `CpuSegmentAnalyzer`를 `AnalysisWorker`에 전달한다.

`cpuThreads`는 추론 스레드 수로 기본 2다. 작은 원거리 차량이 많은 고정 카메라는 `"tileColumns": 2, "tileRows": 2`로 2×2 타일 분석을 켠다. 재현율이 약 2배가 되지만 추론이 4배다.

분석 중 디코딩은 모션 검사와 추론 간격의 최대공약수(균형 모드 125ms)에 맞춰 필요한 프레임만 FFmpeg에서 넘겨받는다. 디코딩은 별도 스레드에서 미리 읽어 추론과 겹친다. 캡처는 분석한 프레임이 메모리에 있을 때 잘라 두고 구간 끝에 병렬로 PNG를 만든다. 이전 구간의 추적 상태에서 이어진 관측처럼 이번 구간에 없는 프레임만 원본을 다시 탐색한다.

캡처는 `project.db.captures`에 저장한다. 작업 DB에 영상의 위치와 등록 당시 크기·수정 시각, 모델 위치와 SHA-256, 추론·추적 설정을 보관한다. 재개 시 원본과 모델을 등록한 경로에서 읽을 수 있어야 한다.

## Intel 내장 GPU

Windows에서 DirectML 지원 빌드를 선택하고 어댑터를 확인한다.

```powershell
dotnet build src/VTag.Worker -p:VTagDirectML=true
dotnet run --no-build --project src/VTag.Worker -p:VTagDirectML=true -- adapters
```

요청 JSON에 `"gpuAdapterIndex": 0`을 추가한다. 값은 `adapters`에서 `(Intel iGPU)`로 표시된 DXGI 번호로 바꾼다. 같은 DirectML 빌드에서 이 항목을 생략하면 CPU로 처리한다. DirectML 세션은 모델 그래프의 CPU 자동 배치를 비활성화한다. 호환되지 않는 그래프, 사용할 수 없는 어댑터와 추론 오류는 구간 단위 CPU 전환으로 처리한다. [ONNX Runtime DirectML 문서](https://onnxruntime.ai/docs/execution-providers/DirectML-ExecutionProvider.html)

GPU 오류가 발생하면 실패한 구간의 결과를 폐기한다. SQLite에 전환 시각, 구간 번호와 원인을 기록한 뒤 마지막 커밋의 추적 상태에서 미완료 구간을 CPU로 다시 처리한다. 워커를 다시 시작해도 해당 작업은 CPU로 이어진다. `status`에서 모델 버전과 전환 기록을 확인하고 `segments project.db <작업 ID>`에서 구간별 공급자와 장치를 확인한다.

CPU 기본 빌드는 ONNX Runtime 1.32.0을 사용한다. `VTagDirectML=true` 빌드는 Windows용 DirectML 패키지 1.24.4를 사용한다. 처리량을 비교할 때는 같은 DirectML 빌드로 모델, 입력, 분석 구간, 모션과 추적 설정을 맞추고 어댑터 선택만 바꾼다. [ONNX Runtime DirectML NuGet 패키지](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime.DirectML/1.24.4)

## L파트 다중 GPU

DirectML 빌드에서 `adapters`로 사용 가능한 DXGI 인덱스를 확인한다. 요청 JSON에 `"useAnyGpu": true`를 지정하면 첫 가용 호환 GPU에 배정된다. `"gpuAdapterIndex": 1`은 지정 장치에서만 대기한다. 두 항목을 생략하면 CPU로 실행한다. 자동 배정은 DB에 저장되며 재시작 후 같은 장치 배정을 사용한다. [ONNX Runtime DirectML 장치 및 세션 규칙](https://onnxruntime.ai/docs/execution-providers/DirectML-ExecutionProvider.html#usage)

```powershell
dotnet build src/VTag.Worker -p:VTagDirectML=true
dotnet run --no-build --project src/VTag.Worker -p:VTagDirectML=true -- adapters
dotnet run --no-build --project src/VTag.Worker -p:VTagDirectML=true -- run-multi project.db 0,1
```

`0,1`은 실제 어댑터 인덱스로 바꾼다. 생략하면 탐색된 하드웨어 어댑터를 사용한다. 선택한 GPU마다 추론 세션 하나를 유지하고 CPU 처리 경로를 하나 둔다. 동일 카메라에서 한 구간씩 처리하며 대기 우선순위를 다음 구간 배정에 반영한다. 담당 GPU가 추론 중 실패하면 미완료 구간부터 CPU로 이어진다. 선택 목록에 없는 GPU에 고정된 작업은 대기 상태로 남는다. 한 장치로 복구할 때는 기존 `run project.db`를 사용할 수 있다.

`status`에서 카메라, 진행률과 전환 사유를 확인한다. `segments project.db <작업 ID>`에서 실제 장치와 공급자를 확인한다. 다른 콘솔에서 `priority project.db <작업 ID> <정수>`로 우선순위를 바꾸거나 `pause`와 `resume`을 사용할 수 있다. `run-multi`가 끝나면 해당 실행의 장치별 영상 처리 시간, 배속, 전체 경과 시간과 워커의 최대 작업 집합을 출력한다.

실제 장기간 시험에서는 4개 카메라로 각각 72시간의 녹화를 등록한다. 동일한 영상·모델·설정으로 새 DB를 만들어 단일 장치와 복수 장치로 각각 실행한다. 16분할 재생을 함께 실행하고 탐색 응답과 화면 정체를 기록한다. 강제 종료 복구 뒤 완료 범위, 통과 수, 이벤트 키와 원본 프레임을 기준 실행과 비교한다.

```powershell
dotnet run --project tests/VTag.Worker.Verification -- --soak
$env:VTAG_VERIFY_MULTI_LOAD = "1"
dotnet run --project tests/VTag.Desktop.Verification
dotnet run --project tests/VTag.Media.Verification -- --proxy-profile
```

`--soak`은 4개 카메라의 72시간 타임라인을 120초 구간으로 나눠 8,640개 커밋을 검증한다. 기본 검증은 모의 추론을 사용한다. 재생 부하 검증은 16개의 합성 영상 연결과 실제 FFmpeg·ONNX 분석 작업을 사용한다. 프록시 진단은 10·15·30 fps 상한별 생성 시간, 저장 크기, 반복 탐색 시간과 원본 대비 프레임 시각 차이를 측정한다. 마지막 인자로 운영 표본 경로를 지정할 수 있다. 재생·분석에 프록시를 적용하려면 운영 표본에서 디코딩 병목, 비용 회수 시점과 필요한 PTS 정확도를 먼저 확인한다. [FFmpeg 타임스탬프 옵션](https://ffmpeg.org/ffmpeg.html#Advanced-options)

## J파트 상세 분석

요청 JSON에 `"detailMode": "Immediate"`를 지정하면 기본 분석을 마친 뒤 차량 후보의 저장 캡처를 분석한다. 기본값 `"OnSearch"`는 데스크톱 검색에서 선택한 후보를 대기열에 등록한다. 기존 실행도 상세 검색에서 사용할 수 있다.

```powershell
dotnet run --project src/VTag.Worker -- detail project.db
```

`detail`은 이미 등록된 상세 대기열을 처리한다. 기본 분석 워커는 두 단계에 같은 작업 우선순위를 적용한다. 동순위에서는 기본 구간을 먼저 처리한다. 다중 장치 실행은 진행 중인 구간이 저장된 뒤 상세 객체를 한 번에 하나씩 처리한다. 두 실행은 프로젝트별 워커 잠금을 공유한다.

`pause`는 현재 구간 또는 객체 저장 뒤 다음 기본·상세 작업을 모두 멈춘다. `resume`은 두 단계를 재개한다. 기본 구간을 모두 완료한 뒤에도 남은 상세 작업을 일시정지할 수 있다. 상세 결과는 객체 단위로 저장하며, 대표 캡처가 교체되면 해당 객체를 다시 분류한다. 사용자 확정과 수정은 자동 판정과 별도로 저장한다. 이전 v4 DB를 쓰기 모드로 처음 열면 누락된 오류 열을 추가하고 v5로 올린다.

세부 차종은 기존 실행의 COCO ONNX 모델을 저장 캡처에 다시 적용해 자전거, 자동차, 오토바이, 버스, 트럭으로 분류한다. 차체 색은 박스의 차체 영역에서 계산한다. 신뢰도가 낮거나 캡처끼리 판정이 다르면 해당 속성을 미정으로 둔다. 모델과 FFmpeg는 기본 실행에서 등록한 경로와 형식을 사용한다.

## 검증

```powershell
dotnet run --project tests/VTag.Worker.Verification
```

검증기는 합성 MP4를 만들고 저장소의 합성 ONNX 모델로 실제 CPU 추론을 실행한다. 구간과 제외 경계, 점수 하한, 원본 PTS, 계수, 캡처, 추적 체크포인트를 확인한다. 구간 커밋 직전과 직후에 검증용 자식 프로세스를 강제 종료하고 결과를 연속 실행과 비교한다. 잘못된 범위와 중복 결과 키가 각각 작업을 일시정지시키고, 같은 워커가 다음 정상 작업을 완료하는지도 확인한다.

기본 검증은 GPU 초기화 오류와 두 번째 구간 처리 중 오류를 주입한다. CPU 전환을 기록한 뒤 워커를 중단하고 DB를 다시 열어 저장된 전환 상태, 재개 위치, 계수와 결과를 확인한다. 실제 Intel GPU에서도 같은 시험을 실행하려면 확인한 DXGI 번호를 지정한다.

```powershell
$env:VTAG_VERIFY_DIRECTML = "0"
dotnet run --project tests/VTag.Worker.Verification -p:VTagDirectML=true
```

장치 검증은 합성 영상의 예상 검출·계수와 저장된 CPU·GPU 결과를 비교한다. 출력의 배속은 완료 영상 시간 ÷ 디코딩·추론·캡처·SQLite 저장에 걸린 시간이다. 현장 성능을 평가할 때는 라벨링한 주간·야간 CCTV 클립과 운영 ONNX 모델로 같은 측정을 반복한다.
