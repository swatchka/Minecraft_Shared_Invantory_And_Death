# Minecraft Shared Inventory & Shared Death

Paper 26.4 (Java 25)용 **인벤토리 공유(SharedInventory)** 및 **공동 죽음(SharedDeath)** 마인크래프트 플러그인 저장소입니다.

## 1. SharedInventory (`shared-inventory/`)
접속 중인 서바이벌/모험 모드 플레이어 간 **실시간 41칸(보관함·핫바·갑옷·왼손) 인벤토리 공유 플러그인** (`v1.3.2`)

- **슬롯별 1틱 차분 동기화**: 서로 다른 칸의 동시 변경(도구 내구도 변화 vs 아이템 줍기)이 덮어쓰이지 않도록 칸 단위로 동기화
- **동시 채굴 끊김 방지**: 블록 채굴 중 손에 든 도구/스택의 갱신 패킷을 보류하고 변화량만 합산해 채굴 진행도 초기화 방지
- **복사 방지 (Anti-Dupe)**:
  - 조작 직전 즉시 동기화 + 마우스 커서·2×2 개인 제작칸·동일 틱 상호 배제 잠금
  - 비스택 아이템(도구·갑옷·셜커박스·꾸러미 등) `PDC UUID` 자동 태깅 및 재귀 중복 제거
  - 상자·통·셜커박스 등 순수 저장소 클릭 전·후 보존 법칙 검산 및 롤백
  - 동시 사망 시 드롭 중복 방지
- **맵별 독립 저장**: 각 맵 폴더 내부(`shared-inventory.yml`)에 저장되어 맵 전환·삭제 시 자동 분리
- **명령어 (OP)**: `/sharedinv on | off | status | clear`

## 2. SharedDeath (`shared-death/`)
**하드코어 목숨 공유(공동 죽음) 플러그인** (`v1.0.0`)

- 접속 중인 서바이벌/모험 모드 플레이어 중 1명이 사망하면 나머지 모든 플레이어가 즉시 함께 사망
- 무한 연쇄 사망 방지, 불사의 토템 정상 동작, 별도 공지 문구·효과음 없음
- **명령어 (OP)**: `/shareddeath on | off | status`

## 빌드 방법

Paper API JAR(`paper-api-*.jar`)와 Java 25 환경에서 각 폴더의 `build.ps1` 스크립트를 실행하면 `server/plugins/` 경로에 `.jar` 파일이 생성됩니다.

```powershell
# 인벤토리 공유 플러그인 빌드
powershell -ExecutionPolicy Bypass -File shared-inventory/build.ps1

# 공동 죽음 플러그인 빌드
powershell -ExecutionPolicy Bypass -File shared-death/build.ps1
```
