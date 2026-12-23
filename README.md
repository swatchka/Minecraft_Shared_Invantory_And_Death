# Minecraft Shared Inventory, Shared Death & Room Project

Paper 26.4 (Java 25) 기반 마인크래프트 플러그인 3종과 전용 Windows WPF 서버 매니저 런처 프로젝트입니다.

## 구성 요소

### 1. SharedInventory (`shared-inventory/`)
접속 중인 서바이벌/모험 모드 플레이어 간 **실시간 41칸(보관함·핫바·갑옷·왼손) 인벤토리 공유 플러그인** (`v1.3.2`)
- **슬롯별 1틱 차분 동기화**: 서로 다른 칸의 동시 변경(채굴 내구도 vs 아이템 줍기)이 덮어쓰이지 않도록 슬롯 단위로 동기화
- **채굴 끊김 방지**: 블록 채굴 중 손에 든 도구/스택의 갱신 패킷을 보류하고 변화량만 합산
- **복사 방지(Anti-Dupe)**:
  - 조작 직전 동기화 + 커서/2×2 제작칸/동일 틱 상호 배제 잠금
  - 비스택 아이템(도구·갑옷·셜커박스·꾸러미 등) `PDC UUID` 자동 태깅 및 재귀 중복 제거
  - 상자·통·셜커박스 등 순수 저장소 클릭 전·후 보존 법칙 검산 및 롤백
  - 동시 사망 시 드롭 중복 방지
- **맵별 독립 저장**: 각 맵 폴더 내부(`shared-inventory.yml`)에 저장되어 맵 전환·삭제 시 자동 분리
- 명령어(OP): `/sharedinv on | off | status | clear`
- 빌드: `shared-inventory/build.ps1` → `server/plugins/SharedInventory.jar`

### 2. SharedDeath (`shared-death/`)
**하드코어 목숨 공유(공동 죽음) 플러그인** (`v1.0.0`)
- 접속 중인 서바이벌/모험 플레이어 중 1명이 사망하면 나머지 모든 플레이어가 즉시 함께 사망 (무한 연쇄 방지, 불사의 토템 정상 동작, 별도 문구·효과음 없음)
- 명령어(OP): `/shareddeath on | off | status`
- 빌드: `shared-death/build.ps1` → `server/plugins/SharedDeath.jar`

### 3. RoomProject (`plugin/`)
**특정 구역 권한 격리 플러그인** (`v0.1.0`)
- 소유자·허용 멤버 외의 플레이어 진입(이동·텔레포트), 상호작용, 블록 설치·파괴 및 경계 안팎의 액체·피스톤·뼛가루·구조물 성장·폭발 블록 피해를 차단
- 명령어:
  - `/room chunk <name>` — 현재 청크 전체 높이 지정
  - `/room pos1`, `/room pos2`, `/room create <name>` — 직육면체 구역 지정
  - `/room trust <room> <online-player>` — 권한 부여
  - `/room list` — 룸 목록
  - `/room remove <room>` — 룸 해제
- 빌드: `build.ps1` / `build.cmd` → `server/plugins/RoomProject.jar`

### 4. Room Server Manager (`launcher/`)
**Windows WPF(.NET 7) 전용 서버 관리 GUI 앱**
- 서버 시작 / 정상 종료(`stop`) / 재시작 / 플러그인 빌드 후 시작
- 실시간 콘솔 로그 출력 및 명령어 입력(`↑`/`↓` 히스토리 지원)
- 로컬(`127.0.0.1:25565`) 및 외부 공인 IP 접속 주소 표시·복사, Windows 방화벽 `25565` 원클릭 허용
- **맵 관리 창**: 맵 전환, 새 맵 생성(일반·평지·큰 바이옴·증폭·하드코어), 기존 맵(`level.dat`) 가져오기, ZIP 백업, 삭제
- 단일 인스턴스 및 스트림덱 CLI 인자(`--toggle`, `--start`, `--stop`, `--restart`, `--build-restart`) 지원

## 로컬 실행 환경 안내

이 저장소에는 용량 및 보안상의 이유로 `jdk/`(Java 25), `server/`(Paper 26.4 실행 파일·월드·로그·설정), 빌드 산출물(`app/`, `*/build/`)은 제외되어 있습니다.

1. `jdk/`에 Java 25, `server/paper.jar`에 Paper 26.4를 배치한 뒤 `start.cmd`(또는 `start.ps1`)로 최초 1회 실행해 라이브러리를 추출합니다.
2. 각 플러그인 빌드 스크립트(`build.ps1`, `shared-death/build.ps1`, `shared-inventory/build.ps1`)를 실행해 `server/plugins/`에 JAR을 생성합니다.
3. GUI 런처 빌드:
   ```powershell
   dotnet publish launcher/RoomServerManager.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o app
   ```
