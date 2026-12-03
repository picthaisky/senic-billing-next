# Deploy ด้วย Docker Compose + Portainer (Git-based stack)

เอกสารนี้สำหรับคนที่ตั้งค่าและดูแล server ของ Senic Billing Next

อย่าใส่รหัสผ่าน key หรือข้อมูลลูกค้าลงใน ticket แชต หรือเว็บไซต์ใด ๆ ทุกคำสั่งในเอกสารนี้เขียนให้ไม่พิมพ์ค่าลับออกมา

## ภาพรวม

```text
push เข้า main (เฉพาะเมื่อแก้ backend/, frontend/, admin-frontend/, contracts/, deploy/ หรือ workflow)
   │
   ▼
GitHub Actions (.github/workflows/deploy.yml)
   1. รัน CI ทั้งหมด (ci.yml): test ของ backend, frontend ทั้งสอง, contract, ไฟล์ deploy และ migration
   2. build image 3 ตัวแล้ว push ขึ้น GHCR พร้อม tag ของ commit (sha-xxxxxxxxxxxx) และ latest
   3. สั่ง Portainer ให้ redeploy stack (ผ่าน API หรือ webhook)
   4. รอจน /api/health รายงานเวอร์ชันใหม่ (header X-App-Version) ถ้าไม่ใช่เวอร์ชันนี้ run จะ fail
   (ถ้ายังไม่ได้ตั้งค่าการ deploy ข้อ 3 และ 4 ไม่ทำ และ run มี job "Nothing was deployed")
   │
   ▼
Portainer ดึง deploy/docker-compose.yml จาก Git repo นี้ แล้วรัน stack:
   backup-before-deploy ─┐
   minio-create-bucket ──┼─► backend (.NET) ─► frontend, admin-frontend (nginx + React)
   database, minio ──────┘
   backup, backup-offsite (ทำงานตลอด)
```

Stack เป็นแบบ **Git-based**: Portainer อ่านไฟล์ compose จาก repo โดยตรง การแก้ไฟล์ compose จึง deploy ด้วยขั้นตอนเดียวกับโค้ด

| ไฟล์ | หน้าที่ |
| --- | --- |
| `deploy/docker-compose.yml` | Stack ของ production |
| `deploy/docker-compose.admin.yml` | (ใส่เมื่อจำเป็น) เปิดพอร์ต PostgreSQL และ MinIO เฉพาะ `127.0.0.1` สำหรับงานดูแลระบบ |
| `deploy/stack.env.example` | รายการตัวแปรของ stack พร้อมค่าเริ่มต้นและคำอธิบาย (ไม่มีอะไรอ่านไฟล์นี้ตอน deploy) |
| `deploy/portainer.mjs` | Script สั่ง Portainer: `create`, `preflight`, `deploy`, `wait-healthy` |
| `deploy/check-migrations.mjs` | ตรวจว่า migration ที่ publish แล้วไม่ถูกแก้ |
| `deploy/check-tracked-files.mjs` | ตรวจว่าไม่มีไฟล์ที่ต้องอยู่เฉพาะในเครื่อง (`stack.env`, build output, ...) ถูก commit |
| `deploy/contract-check.mjs` | รัน backend จริงบนฐานข้อมูลเปล่าแล้วเทียบคำตอบกับสัญญากับ tenants platform |
| `deploy/*.test.mjs` | Test ของไฟล์ข้างบนและของเอกสารนี้: `node --test deploy/*.test.mjs` |
| `.github/workflows/ci.yml` | Test ทุก pull request (และถูกเรียกก่อน deploy ทุกครั้ง) |
| `.github/workflows/deploy.yml` | Build image และ deploy เมื่อ push เข้า `main` |
| `.github/workflows/portainer-stack.yml` | สร้าง stack ครั้งแรก (กดรันเอง) |

Container ทั้งหมดของ stack มีชื่อตายตัว คำสั่งในเอกสารนี้ใช้ชื่อเหล่านี้ได้เลย:

| Service | Container | หน้าที่ | พอร์ตบน host (ค่าเริ่มต้น) |
| --- | --- | --- | --- |
| `database` | `senic-db` | PostgreSQL 16, volume `senic-pgdata` | ไม่มี |
| `backup-before-deploy` | `senic-backup-before-deploy` | dump ฐานข้อมูลก่อน backend รุ่นใหม่ start (รันครั้งเดียวต่อการ deploy) | ไม่มี |
| `backup` | `senic-backup` | dump ฐานข้อมูลตามเวลา ลง volume `senic-db-backups` | ไม่มี |
| `backup-offsite` | `senic-backup-offsite` | คัดลอก dump, App_Data และไฟล์ใน MinIO ไปที่เก็บนอก server | ไม่มี |
| `backend` | `senic-backend` | API (.NET), volume `senic-app-data` | `127.0.0.1:8080` (`BACKEND_BIND`, `BACKEND_PORT`) |
| `frontend` | `senic-frontend` | เว็บของลูกค้า (SME) | `0.0.0.0:8810` (`FRONTEND_BIND`, `FRONTEND_PORT`) |
| `admin-frontend` | `senic-admin-frontend` | เว็บของผู้ให้บริการ (Super Admin) | `0.0.0.0:8811` (`ADMIN_FRONTEND_BIND`, `ADMIN_FRONTEND_PORT`) |
| `minio` | `senic-minio` | ที่เก็บไฟล์แนบและโลโก้, volume `senic-minio-data` | ไม่มี |
| `minio-create-bucket` | `senic-minio-setup` | สร้าง bucket และทำให้ทุก bucket เป็น private (รันครั้งเดียวต่อการ deploy) | ไม่มี |

**ต่างจาก stack อื่นของ Senic โดยตั้งใจ:** POS และ tenants platform ไม่กำหนด `container_name` แต่ Billing กำหนดไว้ทุก service
เพราะคำสั่งของผู้ดูแลระบบและ container ที่รันอยู่จริงใช้ชื่อเหล่านี้ ห้ามลบหรือเปลี่ยน (test ใน `deploy/compose.test.mjs` จะ fail)
ผลพลอยได้คือ stack ชุดที่สองของ Billing start บน host เดียวกันไม่ได้ (ชื่อ container ชนกัน) จึงไม่มีทางเผลอเปิด stack ใหม่ที่ใช้ volume เปล่า

พอร์ต 8081 ของ backend (integration API ของ tenants platform) **ไม่ publish ออก host และ nginx ไม่ส่งต่อ** เข้าถึงได้เฉพาะจาก network `senic-internal` ที่ชื่อ `senic-billing-api`

## ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)

ทำหัวข้อนี้ครั้งเดียว กับ stack ที่สร้างก่อนการเปลี่ยนแปลงนี้ (ไฟล์ compose อยู่ที่ `docker-compose.yml` ที่ root ของ repo และ CI คือ `.github/workflows/ci-cd.yml`)
Stack ที่สร้างใหม่หลังจากนี้ไม่ต้องทำ ให้ข้ามไปที่ "สิ่งที่ต้องมีก่อน"

ทำ**ตามลำดับ** ทุกขั้นมีวิธีตรวจและวิธีย้อนกลับ ไม่มีขั้นใดลบข้อมูล ห้ามใช้ `docker compose down -v` หรือลบ volume ในทุกกรณี

**อะไรเปลี่ยน อะไรไม่เปลี่ยน**

| เรื่อง | เดิม | ใหม่ | ผลกับ stack ที่รันอยู่ |
| --- | --- | --- | --- |
| ไฟล์ compose | `docker-compose.yml` (root) | `deploy/docker-compose.yml` | stack แบบ Git ต้องชี้ไปที่ path ใหม่ (ขั้น 4) |
| ไฟล์สำหรับงานดูแลระบบ | `docker-compose.admin.yml` (root) | `deploy/docker-compose.admin.yml` | ถ้าใส่ไว้เป็น Additional path ต้องแก้เป็น path ใหม่ |
| ที่อยู่ image | `ghcr.io/${GITHUB_REPOSITORY}-backend` | `${IMAGE_REGISTRY}/senic-billing-next-backend` (ค่าเริ่มต้น `ghcr.io/picthaisky`) | ได้ image เดิมทุกตัว ถ้า `GITHUB_REPOSITORY` เดิมเป็น `picthaisky/senic-billing-next` (ขั้น 3) |
| network ของ stack (`senic-network`) | Docker เลือก subnet ให้เอง | `STACK_SUBNET` ค่าเริ่มต้น `172.30.4.0/24` | network ต้องถูกสร้างใหม่ (ขั้น 5) |
| Workflow | `ci-cd.yml` | `ci.yml`, `deploy.yml`, `portainer-stack.yml` | secret ย้ายไปที่ environment `production`, ต้องตั้ง `HEALTH_URL` (ขั้น 6) |
| ตัวแปรเวลารอของ CI | `DEPLOY_REQUEST_TIMEOUT_SECONDS`, `DEPLOY_WAIT_SECONDS` | `DEPLOY_TIMEOUT_SECONDS`, `HEALTH_TIMEOUT_SECONDS` | เปลี่ยนชื่อถ้าเคยตั้งไว้ (ขั้น 6) |
| ไม่เปลี่ยน | ชื่อ service, `container_name`, ชื่อ volume (`senic-pgdata`, `senic-minio-data`, `senic-app-data`, `senic-db-backups`), ชื่อ image, พอร์ตที่ publish, alias `senic-billing-api`, โฟลเดอร์สำรอง `senic-billing`, ฐานข้อมูล (ไม่มี migration ใหม่) | | |

ลำดับโดยสรุป: ขั้น 0–1 ทำก่อน merge, merge, ขั้น 2–7 ทำหลัง merge ระหว่างนั้น stack เดิมทำงานต่อตามปกติ
ช่วงที่ระบบหยุดมีเพียงตอนสร้าง stack ใหม่หรือสร้าง network ใหม่ (ขั้น 4–5 ประมาณหนึ่งถึงสองนาที) และตอน deploy ครั้งแรก (ขั้น 7)

### ขั้น 0: ก่อน merge ปิดทางที่จะ deploy เองโดยไม่ตั้งใจ

เมื่อ merge เข้า `main` workflow Deploy จะเริ่มทันที ถ้า stack ยังชี้ที่ `docker-compose.yml` ที่ root ซึ่งไม่มีแล้วใน `main` การ redeploy จะล้มเหลว
จึงให้ deploy รอการอนุมัติไว้ก่อน

1. GitHub → **Settings → Environments** ถ้ายังไม่มี environment ชื่อ `production` ให้กด **New environment** สร้าง
   แล้วเปิด **Required reviewers** ใส่ชื่อตัวเอง กด **Save protection rules**
   job `Deploy with Portainer` จะรอให้กดอนุมัติก่อนแตะ stack
2. Portainer → **Stacks** → stack ของ Billing → ถ้า **GitOps updates** เปิดอยู่แบบ **Polling** ให้ปิด (Portainer จะดึง `main` เองแล้วหาไฟล์เดิมไม่เจอ)
   จดไว้ว่าเดิมตั้งอย่างไร แบบ Webhook ปล่อยไว้ได้ เพราะ CI เป็นผู้เรียก และ CI จะรออนุมัติ

ตรวจ: หน้า environment `production` แสดง Required reviewers และหน้า stack แสดงว่า polling ปิด
ย้อนกลับ: เอา reviewer ออก และเปิด polling คืนตามที่จดไว้

### ขั้น 1: บันทึกสภาพปัจจุบันและสำรองข้อมูล

ทำบน server ขณะที่ระบบรุ่นปัจจุบันยังทำงาน ผลของขั้นนี้ใช้ตรวจในขั้นถัดไปและใช้ย้อนกลับ

```bash
# ชื่อ stack (= ชื่อ Compose project) ส่วนหนึ่งของชื่อ volume และ network ทุกตัว
STACK="$(docker inspect senic-backend --format '{{index .Config.Labels "com.docker.compose.project"}}')"; echo "$STACK"

# volume ที่ใช้อยู่จริง ต้องได้ชื่อเดิมทุกตัวหลังย้าย
for c in senic-db senic-minio senic-backend senic-backup; do
  docker inspect "$c" --format '{{.Name}}{{range .Mounts}} {{.Name}}->{{.Destination}}{{end}}'
done

# image ที่รันอยู่ (digest ไม่เปลี่ยนตาม latest)
for c in senic-backend senic-frontend senic-admin-frontend; do
  docker inspect "$c" --format '{{.Name}} {{.Config.Image}}'
  docker image inspect "$(docker inspect "$c" --format '{{.Image}}')" --format '  {{index .RepoDigests 0}}'
done

# เวอร์ชันที่รันอยู่ (sha-... ใช้ตรึง IMAGE_TAG ในขั้น 4)
docker exec senic-backend curl -s -o /dev/null -D - http://localhost:8080/health | grep -i x-app-version

# network ของ stack และ subnet ปัจจุบัน (ยังว่างหรือเป็นช่วงที่ Docker เลือกให้)
docker network inspect "${STACK}_senic-network" --format '{{.Name}} {{range .IPAM.Config}}{{.Subnet}}{{end}}'
```

สำรองข้อมูล แล้วคัดลอกออกนอก server:

```bash
# dump ฐานข้อมูล ตรวจว่าอ่านได้ แล้วคัดลอกออกมา
docker exec senic-backup sh -c 'f=/backups/manual-before-move-$(date -u +%Y%m%dT%H%M%SZ); pg_dump -Fc -f "$f.partial" \
  && pg_restore --list "$f.partial" > /dev/null && mv "$f.partial" "$f.dump" && echo "written: $f.dump"'
docker cp senic-backup:/backups/<ชื่อไฟล์ที่พิมพ์ออกมา> .

# ไฟล์แนบ (MinIO) และ App_Data ไม่อยู่ใน dump: เก็บเป็น tar
docker run --rm -v "${STACK}_senic-minio-data":/data:ro -v "$PWD":/out postgres:16-alpine tar -C /data -czf /out/minio-data.tgz .
docker run --rm -v "${STACK}_senic-app-data":/data:ro -v "$PWD":/out postgres:16-alpine tar -C /data -czf /out/app-data.tgz .
```

(สำเนาโฟลเดอร์ของ MinIO ที่ทำขณะ MinIO ทำงานเป็นแบบ best-effort ถ้าต้องการให้ตรงทุกไบต์ ให้ `docker stop senic-minio` ระหว่างคำสั่งแรกแล้ว `docker start senic-minio`)

บันทึกใน Portainer:

- **ตัวแปรของ stack**: stack → **Editor** (หรือส่วน Environment variables) → **Advanced mode** คัดลอกข้อความทั้งหมดไปเก็บในที่เก็บค่าลับขององค์กร ห้ามเก็บในโฟลเดอร์ของ repo แล้วจด**เฉพาะชื่อ**ตัวแปรที่ตั้งไว้ และค่าของ `GITHUB_REPOSITORY` กับ `IMAGE_TAG` (ไม่ใช่ค่าลับ)
- **รุ่นของ Portainer**: ดูที่มุมล่างซ้ายของหน้า Portainer
- **GitOps updates** และ **Additional paths** ของ stack (ถ้ามี)

ตรวจ: ไฟล์ dump และ tar ทั้งสองอยู่นอก server แล้ว และมีรายการ volume, digest, เวอร์ชัน, ชื่อตัวแปร
ย้อนกลับ: ขั้นนี้ไม่เปลี่ยนอะไร ไฟล์ `manual-*` ใน `/backups` ไม่ถูกลบอัตโนมัติ ลบเองเมื่อไม่ต้องใช้

### ขั้น 2: stack เป็นแบบ Git หรือวางไว้ในเอดิเตอร์

ดูได้สองทาง:

- **Portainer UI**: Stacks → stack ของ Billing ถ้ามีส่วน **Git repository** (URL, reference, compose path และปุ่ม **Pull and redeploy**) เป็น stack แบบ Git
  ถ้ามีแต่แท็บ **Editor** ที่แสดงเนื้อไฟล์ และไม่มีส่วน Git เป็น stack ที่วางในเอดิเตอร์ (หรืออัปโหลดไฟล์)
- **API ของ Portainer** (แสดงเฉพาะชื่อตัวแปร ไม่แสดงค่า ต้องมี `curl` และ `jq`):

```bash
read -rp 'Portainer address (https://...): ' PORTAINER_URL
read -rsp 'Portainer access token: ' PORTAINER_API_KEY; echo
curl -s -H "X-API-Key: $PORTAINER_API_KEY" "$PORTAINER_URL/api/stacks" | jq '.[] | {Id, Name, EndpointId, EntryPoint,
  AdditionalFiles, GitURL: .GitConfig.URL, GitRef: .GitConfig.ReferenceName, ComposePath: .GitConfig.ConfigFilePath,
  Polling: .AutoUpdate.Interval, Webhook: ((.AutoUpdate.Webhook // "") != ""), Variables: [.Env[]?.name]}'
unset PORTAINER_API_KEY
```

`GitURL` เป็น `null` = วางในเอดิเตอร์ (กรณี B ในขั้น 4) มีค่า = แบบ Git (กรณี A) `ComposePath` ของ stack เดิมควรเป็น `docker-compose.yml`
จด `Id`, `Name` และ `EndpointId` ไว้ ถ้าเห็น stack ชื่อเดียวกันสองตัวบน environment ต่างกัน ใช้ `PORTAINER_STACK_ID` ในขั้น 6

ตรวจ / ย้อนกลับ: ขั้นนี้อ่านอย่างเดียว

### ขั้น 3: ตัวแปรของ stack ที่ต้องแก้

เตรียมข้อความตัวแปรที่คัดลอกไว้ในขั้น 1 ให้พร้อมใช้ในขั้น 4:

- **`GITHUB_REPOSITORY` → `IMAGE_REGISTRY`**: ไฟล์ใหม่ไม่อ่าน `GITHUB_REPOSITORY` แล้ว ชื่อ image คือ `<IMAGE_REGISTRY>/senic-billing-next-backend` (และ `-frontend`, `-admin-frontend`)
  - ถ้าค่าเดิมคือ `picthaisky/senic-billing-next` ไม่ต้องตั้ง `IMAGE_REGISTRY` (ค่าเริ่มต้น `ghcr.io/picthaisky` ได้ image เดิม) ลบ `GITHUB_REPOSITORY` ออก
  - ถ้าเป็นค่าอื่น `<owner>/senic-billing-next` ให้ตั้ง `IMAGE_REGISTRY=ghcr.io/<owner>` (ตัวเล็กทั้งหมด) ถ้าชื่อ repo ไม่ใช่ `senic-billing-next` image จะไม่ตรง หยุดและแจ้งผู้พัฒนา
  - การปล่อย `GITHUB_REPOSITORY` ค้างไว้ไม่มีผลอะไร แต่ทำให้สับสน
- **`IMAGE_TAG`**: ตั้งเป็นเวอร์ชันที่รันอยู่ซึ่งได้จากขั้น 1 (`sha-...`) เพื่อให้การย้ายครั้งนี้เปลี่ยนแค่ไฟล์ stack ไม่เปลี่ยนรุ่นของโปรแกรม
  ถ้าค่าในขั้น 1 ไม่ใช่ `sha-...` (เช่น `unknown`) แปลว่า image ที่รันอยู่เก่ากว่าระบบ tag นี้ ตั้ง `latest` แล้วยอมรับว่าขั้น 4 จะได้โปรแกรมรุ่นใหม่ไปด้วย
- **`STACK_SUBNET`**: ไม่ต้องตั้ง เว้นแต่ `172.30.4.0/24` ถูกใช้แล้วบน host (ขั้น 5 มีคำสั่งตรวจ)

ตรวจ: ข้อความที่เตรียมไว้มี `DB_PASSWORD`, `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD`, `JWT_SECRET` ครบ และไม่มี `GITHUB_REPOSITORY`
ย้อนกลับ: ยังไม่ได้เปลี่ยนอะไรบน server

### ขั้น 4: ชี้ stack ไปที่ deploy/docker-compose.yml

**ทำหลัง merge แล้วเท่านั้น** (Portainer อ่านไฟล์จาก `main` ซึ่งต้องมี `deploy/docker-compose.yml` แล้ว) ระหว่างรอ run ของ Deploy จะค้างที่การอนุมัติ ไม่ต้องกด

**ทำไมข้อมูลไม่หาย:** Compose ตั้งชื่อ volume เป็น `<ชื่อ project>_<key>` เช่น `<stack>_senic-pgdata` และใน Portainer ชื่อ project คือชื่อ stack
การย้ายไฟล์ไม่เปลี่ยน key ของ volume และไม่ได้ตั้ง `name:` ให้ project ในไฟล์ ดังนั้น**ตราบที่ stack ใช้ชื่อเดิม ก็ใช้ volume เดิม**
ถ้าสร้าง stack ด้วยชื่ออื่น Compose จะสร้าง volume ใหม่ที่ว่างเปล่า (และ start ไม่ได้เพราะชื่อ container ชนกับของเดิม)

**กรณี A: stack แบบ Git** (ส่วนใหญ่ Portainer ไม่ให้แก้ compose path ของ stack แบบ Git ที่สร้างแล้ว)

- ถ้าหน้า stack ของ Portainer รุ่นที่ใช้อยู่**มีช่อง compose path ที่แก้ได้**: แก้เป็น `deploy/docker-compose.yml`
  (และ Additional path ถ้ามีเป็น `deploy/docker-compose.admin.yml`) แก้ตัวแปรตามขั้น 3 แล้วกด **Pull and redeploy** แล้วไปที่ "ตรวจ" ด้านล่าง
- ถ้าแก้ไม่ได้ ให้สร้าง stack ใหม่ด้วย**ชื่อเดิม**:
  1. ทำขั้น 1 ให้เสร็จก่อน (dump และ tar อยู่นอก server, ตัวแปรเก็บไว้แล้ว)
  2. Stacks → เลือก stack → **Delete this stack** Portainer ลบ container และ network ของ stack แต่ไม่ลบ named volume
     **ตรวจทันที**ว่า volume ยังอยู่ครบสี่ตัว:

     ```bash
     docker volume ls --filter name=senic- --format '{{.Name}}'
     ```

     ต้องเห็น `<stack>_senic-pgdata`, `<stack>_senic-minio-data`, `<stack>_senic-app-data`, `<stack>_senic-db-backups`
     ถ้าไม่ครบ หยุด ห้ามสร้าง stack แล้วกู้คืนจากไฟล์ของขั้น 1 ตามหัวข้อ "กู้คืน"
  3. **Add stack** → ชื่อ**เดียวกับเดิมทุกตัวอักษร** (ค่า `$STACK` จากขั้น 1) → **Repository**
     - Repository URL: `https://github.com/picthaisky/senic-billing-next` (ถ้า repo เป็น private ให้เปิด Authentication และใช้ token ที่อ่านได้อย่างเดียว)
     - Repository reference: `refs/heads/main`
     - Compose path: `deploy/docker-compose.yml`
     - Environment variables → **Advanced mode**: วางข้อความจากขั้น 3
     - GitOps updates: ปิดไว้ก่อน (เลือกในขั้น 6)
  4. กด **Deploy the stack** Compose จะสร้าง network `<stack>_senic-network` ใหม่ด้วย subnet ใหม่ (ขั้น 5 จึงเสร็จไปด้วย)

**กรณี B: stack ที่วางในเอดิเตอร์** การ deploy ผ่าน API ของ CI ใช้ได้กับ stack แบบ Git เท่านั้น (`deploy/portainer.mjs` จะปฏิเสธ)
แนะนำให้เปลี่ยนเป็นแบบ Git ด้วยวิธี "สร้าง stack ใหม่ด้วยชื่อเดิม" ของกรณี A ข้อ 1–4
ถ้ายังไม่พร้อม: แทนที่เนื้อหาในเอดิเตอร์ด้วย `deploy/docker-compose.yml` จาก `main` แก้ตัวแปรตามขั้น 3 แล้วกด **Update the stack**
และจากนั้นต้อง deploy ด้วยมือ (แก้ `IMAGE_TAG` แล้ว Update) เพราะ CI แตะ stack แบบนี้ไม่ได้

**ตรวจ** (ทุกกรณี):

```bash
# volume ชื่อเดิมทุกตัว เทียบกับที่จดในขั้น 1
for c in senic-db senic-minio senic-backend senic-backup; do
  docker inspect "$c" --format '{{.Name}}{{range .Mounts}} {{.Name}}->{{.Destination}}{{end}}'
done
# ไม่มี volume ใหม่ที่ชื่อ project อื่น
docker volume ls --filter name=senic- --format '{{.Name}}'
# ทุก container ทำงาน งานครั้งเดียวจบด้วย Exited (0)
docker ps -a --filter name=senic- --format 'table {{.Names}}\t{{.Status}}'
# ยังเป็นเวอร์ชันเดิม (ค่าจากขั้น 1)
docker exec senic-backend curl -s -o /dev/null -D - http://localhost:8080/health | grep -i x-app-version
```

แล้ว login เปิดเอกสารล่าสุดที่มีไฟล์แนบ และเปิด PDF ที่มีโลโก้ ข้อมูลต้องอยู่ครบ

**ย้อนกลับ:**

- volume ชื่อไม่ตรง (สร้างผิดชื่อ): ลบ stack ใหม่ทันที (volume เดิมยังอยู่ ไม่ได้ถูกแตะ) แล้วสร้างใหม่ด้วยชื่อที่ถูก volume ว่างที่เพิ่งถูกสร้างลบได้ด้วย `docker volume rm <ชื่อ project ที่ผิด>_senic-pgdata ...` หลังตรวจชื่อแล้วเท่านั้น
- ต้องการกลับไปใช้ไฟล์เดิม: revert commit ที่ merge ใน `main` (ไฟล์ `docker-compose.yml` กลับมาที่ root) แล้วสร้าง stack ด้วยชื่อเดิม compose path `docker-compose.yml` และใส่ `GITHUB_REPOSITORY` กลับ volume เดิมถูกใช้ต่อเช่นกัน

### ขั้น 5: network ของ stack ได้ subnet ใหม่

ตรวจก่อนว่า `172.30.4.0/24` ว่าง (ไม่มี network อื่นใช้ช่วงที่ซ้อนกัน):

```bash
docker network inspect $(docker network ls -q) --format '{{.Name}} {{range .IPAM.Config}}{{.Subnet}} {{end}}'
```

ถ้าซ้อนกับของอื่น ให้เลือกช่วงว่างแล้วตั้ง `STACK_SUBNET` ใน stack (ช่วงของ Senic: `senic-internal` 172.30.0.0/24, POS 172.30.1.0/24, tenants platform 172.30.2.0/24, Accounting 172.30.3.0/24)

```bash
docker network inspect "${STACK}_senic-network" --format '{{range .IPAM.Config}}{{.Subnet}}{{end}}'
```

- ได้ `172.30.4.0/24` (หรือค่า `STACK_SUBNET`): เสร็จแล้ว (กรณีสร้าง stack ใหม่ในขั้น 4 จะเป็นแบบนี้)
- ได้ค่าอื่นหรือว่าง: network เดิมยังอยู่ ต้องสร้างใหม่ ระบบหยุดประมาณหนึ่งนาที volume ไม่ถูกแตะ
  1. Portainer → stack → **Stop this stack**
  2. ลบ network ของ stack (ไม่ใช่ `senic-internal`):

     ```bash
     docker network rm "${STACK}_senic-network"
     ```

     ถ้าขึ้นว่าไม่พบ network แปลว่า Portainer ลบให้แล้ว ทำข้อถัดไปได้เลย ถ้าขึ้นว่ายังมี container ใช้อยู่ ตรวจ `docker ps --filter network="${STACK}_senic-network"` ว่า stack หยุดครบ
  3. Portainer → stack → **Start this stack** (หรือ **Pull and redeploy**)
  4. ตรวจซ้ำด้วยคำสั่งด้านบน และ `docker ps -a --filter name=senic- --format 'table {{.Names}}\t{{.Status}}'`

ย้อนกลับ: ถ้า stack ไม่ start เพราะ subnet ซ้อนกับ network อื่น ตั้ง `STACK_SUBNET` เป็นช่วงที่ว่างแล้ว deploy ใหม่ backend ยังไม่มีการตั้งค่าที่ขึ้นกับช่วงนี้ จึงเปลี่ยนได้อย่างปลอดภัย

### ขั้น 6: ตั้งค่าใน GitHub และเลือกวิธี deploy

1. **ย้าย secret และ variable ระดับ repo ไปที่ environment `production`** (ดูชื่อที่มีด้วย `gh secret list` และ `gh variable list` ซึ่งไม่แสดงค่า หรือที่ Settings → Secrets and variables → Actions)
   - Secret `PORTAINER_WEBHOOK_URL` → สร้างใหม่ใน environment `production` (ดูข้อ 3 ก่อน: stack ที่สร้างใหม่มี webhook ใหม่) แล้วลบตัวระดับ repo
   - Variable `HEALTH_URL` (เช่น `https://<โดเมน>/api/health`) → environment `production` **ตอนนี้บังคับ**: ถ้าตั้งวิธี deploy แล้วแต่ไม่มี `HEALTH_URL` workflow จะ fail ก่อน redeploy (ไม่มีอะไรถูกแตะ)
   - Variable `DEPLOY_REQUEST_TIMEOUT_SECONDS` → ตั้งชื่อใหม่ว่า `DEPLOY_TIMEOUT_SECONDS`, `DEPLOY_WAIT_SECONDS` → `HEALTH_TIMEOUT_SECONDS` (เฉพาะถ้าเคยตั้งไว้) แล้วลบชื่อเดิม
   - secret ระดับ repo ยังถูกอ่านได้จาก job ที่ไม่ต้องอนุมัติ การย้ายเข้า environment ทำให้ Required reviewers มีผลกับค่าเหล่านี้จริง
2. **Required reviewers** ที่เปิดในขั้น 0: จะเก็บไว้ (ทุก deploy ต้องมีคนกดอนุมัติ) หรือเอาออกหลังขั้น 7 ก็ได้ เป็นการตัดสินใจของเจ้าของระบบ
3. **เลือกวิธีเดียว** ตามขั้นที่ 4 ของเอกสารนี้:
   - **API (แนะนำ)**: สร้าง access token ใน Portainer ใส่ secret `PORTAINER_URL`, `PORTAINER_API_KEY` และ variable `PORTAINER_STACK_NAME` (ชื่อจากขั้น 1 ถ้าไม่ใช่ `senic-billing-next`) ปิด GitOps polling ของ stack ลบ secret `PORTAINER_WEBHOOK_URL` ออกได้
   - **Webhook**: stack ที่สร้างใหม่ในขั้น 4 มี**webhook ใหม่** URL เดิมใช้ไม่ได้แล้ว เปิด GitOps updates → Webhook → Re-pull image แล้วคัดลอก URL ใส่ secret `PORTAINER_WEBHOOK_URL`

ตรวจ: `gh secret list --env production` และ `gh variable list --env production` แสดงชื่อที่ตั้งไว้ และ `gh secret list` ระดับ repo ไม่มี `PORTAINER_WEBHOOK_URL` แล้ว
ย้อนกลับ: secret ใส่กลับได้ตลอด workflow เดิม (`ci-cd.yml`) ไม่มีแล้ว ชื่อเดิมจึงไม่มีผลอะไร

### ขั้น 7: deploy ครั้งแรกและยืนยันเวอร์ชัน

1. GitHub → **Actions → Deploy** เปิด run ที่เกิดจากการ merge (หรือกด **Run workflow** บน `main`) แล้วกดอนุมัติ job `Deploy with Portainer`
2. run ต้องเขียว และ log ของขั้น "Wait for the new version" ต้องมี `Deployed and confirmed`
   - ถ้าได้ job "Nothing was deployed": ยังไม่ได้ตั้ง secret ของขั้น 6 ใน environment `production`
   - ถ้า fail ที่ "Redeploy the stack" ด้วยข้อความ `uses the compose file "docker-compose.yml"` หรือ `not created from a Git repository`: ขั้น 4 ยังไม่เสร็จ ไม่มีอะไรถูก deploy
3. ยืนยันจากภายนอก ค่าที่ได้ต้องเป็น tag ใน summary ของ run (`sha-...`):

   ```bash
   curl -s -o /dev/null -D - https://<โดเมน>/api/health | grep -i -E '^HTTP|x-app-version'
   ```

4. บน server: `docker ps -a --filter name=senic- --format 'table {{.Names}}\t{{.Status}}'` (`senic-backup-before-deploy` และ `senic-minio-setup` ต้องเป็น `Exited (0)` ตัวอื่น `Up` และ `(healthy)` ถ้ามี health check)
   และ `docker exec senic-backup ls -l /backups` ต้องมี `predeploy-...-sha-....dump` ของการ deploy ครั้งนี้
5. เปิด GitOps polling คืน**เฉพาะ**ถ้าเลือกวิธี "Portainer ที่เข้าจากอินเทอร์เน็ตไม่ได้" แทน CI

ย้อนกลับ: ตามหัวข้อ "Rollback" (ตั้ง `IMAGE_TAG` เป็นค่าจากขั้น 1 แล้ว redeploy) การย้ายไฟล์ไม่ต้องย้อน

## สิ่งที่ต้องมีก่อน

- Server ที่มี Docker (Compose v2) และ Portainer (ออกแบบตาม API ของ Portainer CE 2.x ยังไม่ได้ทดสอบกับ Portainer จริง)
- **HTTPS reverse proxy** (เช่น Nginx Proxy Manager, Traefik, Caddy) ชี้มาที่พอร์ต 8810 (เว็บลูกค้า) และ 8811 (เว็บผู้ให้บริการ)
  nginx ของทั้งสองส่งต่อ `/api/` และ `/hubs/` ไปที่ backend ภายใน Docker เอง ไม่ต้องชี้ proxy ไปที่พอร์ต 8080
- GitHub Actions ต้องเรียก Portainer ได้ ถ้า Portainer อยู่ในเครือข่ายภายใน ดูหัวข้อ "Portainer ที่เข้าจากอินเทอร์เน็ตไม่ได้"
- Docker network `senic-internal` ที่ stack ของ Senic ใช้ร่วมกัน สร้างครั้งเดียวต่อ server ก่อน deploy ครั้งแรก
  (stack ไม่ start ถ้ายังไม่มี และ container เดิมจะทำงานต่อ):

  ```bash
  docker network inspect senic-internal --format '{{.Name}}' || docker network create --subnet 172.30.0.0/24 senic-internal
  ```

- ช่วง `STACK_SUBNET` (ค่าเริ่มต้น `172.30.4.0/24`) ต้องไม่ถูก network อื่นบน host ใช้ (ขั้น 5 ของหัวข้อย้ายมีคำสั่งตรวจ)

## ขั้นที่ 1: ให้ Portainer ดึง image ได้

Workflow Deploy push image ไปที่ `ghcr.io/picthaisky/senic-billing-next-backend`, `-frontend` และ `-admin-frontend`
(owner คือเจ้าของ repo บน GitHub ตัวเล็กทั้งหมด ถ้า publish ที่อื่นให้ตั้ง `IMAGE_REGISTRY`)

ไม่รู้ว่า package เป็น public หรือ private: ดูที่ GitHub → หน้า repo → **Packages** (หรือหน้าโปรไฟล์ของ owner → Packages) → แต่ละ package แสดง Public/Private
หรือบน server ที่ยังไม่ได้ login ลอง `docker pull ghcr.io/picthaisky/senic-billing-next-backend:latest` ถ้าได้ `denied` หรือ `unauthorized` แปลว่า private

Package บน GHCR เริ่มต้นเป็น private เลือกทางใดทางหนึ่ง:

- เปลี่ยน package เป็น public ที่ GitHub → Packages → Package settings → Change visibility
- หรือเพิ่ม registry ใน Portainer ที่ **Registries → Add registry** ใช้ `ghcr.io` กับ GitHub token ที่มีสิทธิ์ `read:packages` เท่านั้น

Image ใหม่จะมีหลัง workflow Deploy รันสำเร็จ (ขั้น build ทำงานได้แม้ยังไม่ได้ตั้งค่า Portainer)

## ขั้นที่ 2: เตรียมค่าความลับ

ค่าที่ใช้จริงอยู่ใน Environment variables ของ stack ใน Portainer เท่านั้น `deploy/stack.env.example` เป็นรายชื่อตัวแปรพร้อมค่าเริ่มต้น
ไม่มีอะไรอ่านไฟล์ `stack.env` ตอน deploy และห้ามเก็บไฟล์ที่มีค่าจริงไว้ในโฟลเดอร์ของ repo (CI fail ถ้าถูก commit)

ใช้ค่าสุ่มยาว ๆ ที่มีแต่ตัวอักษรและตัวเลข (เช่น `openssl rand -hex 32`) แอปรับได้ทุกอักขระ แต่ช่องกรอกหรือไฟล์บางแบบตีความ `"`, `#`, `$` และช่องว่างเอง

ค่าที่ต้องมี (ไม่มีแล้ว stack ไม่ยอม deploy และบอกชื่อตัวแปรที่ขาด):

| ตัวแปร | ค่า |
| --- | --- |
| `DB_PASSWORD` | รหัสผ่านฐานข้อมูล ต้องเป็นรหัสที่ฐานข้อมูล**มีอยู่แล้ว** (ใช้ตอนสร้าง volume ครั้งแรกเท่านั้น) |
| `MINIO_ROOT_USER` | ชื่อผู้ใช้ MinIO อย่างน้อย 3 ตัวอักษร |
| `MINIO_ROOT_PASSWORD` | รหัสผ่าน MinIO อย่างน้อย 8 ตัวอักษร |
| `JWT_SECRET` | key สำหรับลงชื่อ token อย่างน้อย 32 ตัวอักษรสุ่ม เปลี่ยนแล้วทุกคนถูก logout |

ตัวแปรอื่นทั้งหมด (ไม่ตั้ง = ใช้ค่าเริ่มต้นใน `deploy/stack.env.example`):

| กลุ่ม | ตัวแปร |
| --- | --- |
| ฐานข้อมูล | `DB_USER`, `DB_NAME`, `DB_PORT` (พอร์ตบน host ใช้กับไฟล์ admin เท่านั้น ภายใน Docker ใช้ 5432 เสมอ) |
| Image | `IMAGE_TAG` (`latest` หรือ `sha-<12>`), `IMAGE_REGISTRY` |
| พอร์ตและที่อยู่ | `BACKEND_BIND`, `BACKEND_PORT`, `FRONTEND_BIND`, `FRONTEND_PORT`, `ADMIN_FRONTEND_BIND`, `ADMIN_FRONTEND_PORT`, `APP_FRONTEND_BASE_URL`, `APP_ADMIN_BASE_URL` |
| ลงชื่อเข้าใช้ | `JWT_ISSUER`, `JWT_AUDIENCE`, `JWT_EXPIRY`, `BOOTSTRAP_ADMIN_PASSWORD` (ปล่อยว่าง ใช้ครั้งเดียวตาม `docs/security-release-notes.md` แล้วล้าง) |
| แจ้งเตือนเบราว์เซอร์ | `VAPID_SUBJECT`, `VAPID_PUBLIC_KEY`, `VAPID_PRIVATE_KEY` (ว่างทั้งคู่ = ปิด) |
| AI | `GEMINI_API_KEY`, `GEMINI_MODEL` |
| e-Tax | `ETAX_CERT_PATH`, `ETAX_CERT_PASSWORD` |
| ชำระเงิน | `OMISE_PUBLIC_KEY`, `OMISE_SECRET_KEY` |
| อีเมล | `SMTP_HOST`, `SMTP_PORT`, `SMTP_USERNAME`, `SMTP_PASSWORD`, `SMTP_FROM_NAME`, `SMTP_FROM_EMAIL` |
| ที่เก็บไฟล์ | `MINIO_BUCKET_NAME`, `MINIO_API_PORT`, `MINIO_CONSOLE_PORT` (สองตัวหลังใช้กับไฟล์ admin เท่านั้น) |
| สำรองข้อมูล | `BACKUP_INTERVAL_HOURS`, `BACKUP_KEEP_DAYS`, `BACKUP_KEEP_PREDEPLOY`, `BACKUP_S3_BUCKET`, `BACKUP_S3_PREFIX`, `BACKUP_S3_PROVIDER`, `BACKUP_S3_ENDPOINT`, `BACKUP_S3_REGION`, `BACKUP_S3_ACCESS_KEY_ID`, `BACKUP_S3_SECRET_ACCESS_KEY`, `BACKUP_OFFSITE_KEEP_DAYS` (หัวข้อ "สำรองและกู้คืนฐานข้อมูล") |
| Log | `LOG_DRIVER`, `LOG_MAX_SIZE`, `LOG_MAX_FILE` (หัวข้อ "ขนาด log ของ container") |
| Network | `STACK_SUBNET` |
| tenants platform | `PLATFORM_INTERNAL_PORT`, `PLATFORM_ALLOWED_NETWORK`, `PLATFORM_KEY_HASH`, `PLATFORM_KEY_HASH_NEXT`, `PLATFORM_ENFORCE_ENTITLEMENTS`, `PLATFORM_MANAGE_URL` |
| สมัครใช้งานหน้า login | `AUTH_SELF_SIGNUP_ENABLED`, `AUTH_SELF_SIGNUP_URL`, `AUTH_SELF_SIGNUP_PLAN_ID` (`docs/access-release-notes.md`) |

### เปลี่ยนรหัสผ่านและกุญแจ

ทำช่วงที่มีผู้ใช้น้อย การ redeploy แต่ละครั้ง restart backend

1. **รหัสผ่านฐานข้อมูล ลำดับสำคัญ** PostgreSQL อ่าน `DB_PASSWORD` เฉพาะตอนสร้าง volume เปล่า การเปลี่ยนตัวแปรอย่างเดียว**ไม่**เปลี่ยนรหัสของฐานข้อมูลเดิม
   backend จะต่อไม่ได้และ Billing หยุด
   1. เปลี่ยนรหัสในฐานข้อมูลที่รันอยู่ (`\password` ถามสองครั้ง ไม่แสดงและไม่บันทึกลง log):

      ```bash
      docker exec -it senic-db sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
      ```

      แล้วที่ prompt `=#` พิมพ์ `\password` และ `\q`
   2. **ทันที** ตั้ง `DB_PASSWORD` ใน stack เป็นค่าเดียวกันแล้ว redeploy ระหว่างสองข้อนี้ backend ใช้ connection เดิมต่อได้ แต่ connection ใหม่จะล้มเหลว
   3. ตรวจ `/api/health` ถ้าต่อไม่ได้ แปลว่าสองค่าไม่ตรงกัน ทำข้อ 1 ซ้ำด้วยค่าที่อยู่ใน stack ห้ามลบ volume และห้ามกลับไปใช้รหัสเดิม
2. **MinIO**: MinIO อ่าน `MINIO_ROOT_USER` และ `MINIO_ROOT_PASSWORD` ทุกครั้งที่ start และ job ตั้งค่า, backend, off-site copy อ่านคู่เดียวกัน
   ตั้งทั้งสองแล้ว redeploy ครั้งเดียวเปลี่ยนทุกที่ ไฟล์ที่เก็บไว้ยังอยู่ หลังเปลี่ยนให้ลองอัปโหลดและดาวน์โหลดไฟล์แนบหนึ่งไฟล์
3. **`JWT_SECRET`**: ตั้งค่าสุ่มใหม่อย่างน้อย 32 ตัวอักษรแล้ว redeploy **ทุกคนถูก logout** หลัง start แล้ว log ของ backend ต้องไม่มี `JwtSettings:SecretKey (JWT_SECRET) is not usable`
4. **คู่ key ของการแจ้งเตือน (`VAPID_PUBLIC_KEY`, `VAPID_PRIVATE_KEY`)**: เคยอยู่ใน `appsettings*.json` และอยู่ใน image ของ backend ที่ publish ก่อน operations release
   ให้ถือว่าคู่ที่เคยใช้เป็นสาธารณะ สร้างคู่ใหม่ ตั้งทั้งสองตัวแล้ว redeploy ทุกเบราว์เซอร์ต้องสมัครรับแจ้งเตือนใหม่ จึงเลือกเวลาให้ดี
5. ค่าลับอื่นที่เคยอยู่ใน repository (`OMISE_*`, `GEMINI_API_KEY`, `SMTP_PASSWORD`, `ETAX_CERT_PASSWORD`): ตรวจกับผู้ให้บริการแต่ละราย และเปลี่ยนตัวที่เป็นของจริง
6. ข้อ 1–3 รวมเป็น redeploy ครั้งเดียวได้: เปลี่ยนรหัสในฐานข้อมูลก่อน แล้วตั้งตัวแปรทั้งหมด แล้ว redeploy

ผลกระทบของแต่ละค่า: `DB_PASSWORD` ผิด = backend ต่อฐานข้อมูลไม่ได้และ deploy ถัดไปหยุดที่ dump ก่อน deploy, `MINIO_*` ผิด = job ตั้งค่า storage fail และ backend รุ่นใหม่ไม่ start,
`JWT_SECRET` เปลี่ยน = ทุกคน logout, `VAPID_*` เปลี่ยน = ต้องสมัครรับแจ้งเตือนใหม่, key ของ platform (หัวข้อถัดไป) ผิด = platform เรียก integration API ไม่ได้ แต่ผู้ใช้ไม่เห็นผล

### เชื่อมกับ senic-tenants-platform

Platform จัดการลูกค้าและแพ็กเกจผ่าน integration API ของ backend ที่พอร์ต 8081 (`PLATFORM_INTERNAL_PORT`) ซึ่งไม่ publish ออก host
และ nginx ตอบ `404` ให้ `/internal` ทุกรูปแบบตัวพิมพ์ platform เรียกได้ทาง network `senic-internal` ที่ `http://senic-billing-api:8081` เท่านั้น
กติกาทั้งหมดอยู่ที่ `docs/integration-security.md` ของ repo senic-tenants-platform

| ตัวแปร | ค่า |
| --- | --- |
| `PLATFORM_KEY_HASH` | SHA-256 (hex ตัวเล็ก) ของ key ที่ platform ถือ ว่าง = integration API ปิด (`404`) hash ไม่ใช่ค่าลับ |
| `PLATFORM_KEY_HASH_NEXT` | hash ตัวที่สองที่รับได้ ใช้ระหว่างเปลี่ยน key เท่านั้น |
| `PLATFORM_ALLOWED_NETWORK` | ที่อยู่ (หรือช่วง CIDR) ของ platform บน `senic-internal` ว่าง = ไม่รับใครเลย |
| `PLATFORM_ENFORCE_ENTITLEMENTS` | `false` = ใช้แพ็กเกจของ Billing เอง (เหมือนเดิม) `true` = ใช้สิทธิ์จาก platform ลูกค้าที่ยังไม่มีสิทธิ์ login ไม่ได้ เปิดเมื่อทุกรายได้สิทธิ์แล้วเท่านั้น |
| `PLATFORM_MANAGE_URL` | หน้า https ที่ลูกค้าจัดการแพ็กเกจ แสดงเมื่อ `PLATFORM_ENFORCE_ENTITLEMENTS=true` |

สร้าง key และ hash (key ส่งให้ platform อย่างเดียว ไม่ใส่ใน stack นี้):

```bash
KEY="$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"
printf '%s' "$KEY" | sha256sum | cut -d' ' -f1
```

**เปลี่ยน key ของ platform:** ใส่ hash ใหม่ใน `PLATFORM_KEY_HASH_NEXT` แล้ว redeploy, เปลี่ยน key ที่ platform,
จากนั้นย้าย hash ใหม่ไป `PLATFORM_KEY_HASH` ล้าง `PLATFORM_KEY_HASH_NEXT` แล้ว redeploy อีกครั้ง

## ขั้นที่ 3: สร้าง stack (ทำครั้งเดียว)

สำหรับ server ใหม่ stack ที่มีอยู่แล้วให้ทำ "ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)" แทน เลือกวิธีใดวิธีหนึ่ง

**ชื่อ stack คือส่วนหนึ่งของชื่อ volume ทุกตัว** (`<ชื่อ stack>_senic-pgdata`) ตั้งแล้วอย่าเปลี่ยน

### วิธี A: ใน Portainer UI

1. **Stacks → Add stack** ตั้งชื่อ (ตัวเล็ก เช่น `senic-billing-next`) แล้วเลือก **Repository**
2. Repository URL: `https://github.com/picthaisky/senic-billing-next`
   ไม่รู้ว่า repo เป็น public หรือไม่: เปิด URL นี้ในเบราว์เซอร์ที่ไม่ได้ login ถ้าเห็นหน้า repo แปลว่า public ไม่ต้องใส่ credential
   ถ้าเป็น private เปิด **Authentication** ใส่ชื่อผู้ใช้และ token ที่อ่าน repo ได้อย่างเดียว
3. **Repository reference**: `refs/heads/main`
4. **Compose path**: `deploy/docker-compose.yml`
5. **Environment variables** → **Advanced mode**: ใส่ค่าจากขั้นที่ 2 (อย่างน้อยสี่ตัวที่ต้องมี)
6. กด **Deploy the stack** แล้วตรวจตามหัวข้อ "ตรวจ production หลัง deploy"

### วิธี B: ผ่าน GitHub Actions

1. ใน Portainer สร้าง access token: คลิกชื่อผู้ใช้มุมขวาบน → **My account** → **Access tokens** → **Add access token**
   ใช้ผู้ใช้ที่จัดการได้เฉพาะ environment นี้
2. ใน GitHub ไปที่ **Settings → Environments** สร้าง environment ชื่อ `production` แล้วเพิ่ม:

   | ชนิด | ชื่อ | ค่า |
   | --- | --- | --- |
   | Secret | `PORTAINER_URL` | เช่น `https://portainer.example.com` |
   | Secret | `PORTAINER_API_KEY` | access token จากข้อ 1 |
   | Secret | `DB_PASSWORD` | |
   | Secret | `MINIO_ROOT_USER` | |
   | Secret | `MINIO_ROOT_PASSWORD` | |
   | Secret | `JWT_SECRET` | |
   | Secret | `PORTAINER_GIT_TOKEN` | เฉพาะ repo private: token ที่อ่าน repo ได้อย่างเดียว |
   | Variable | `PORTAINER_GIT_USERNAME` | เฉพาะ repo private |
   | Variable | `PORTAINER_ENDPOINT_ID` | เลข environment ใน Portainer (ดูจาก URL `#!/2/docker/...`) |
   | Variable | `PORTAINER_STACK_NAME` | **ต้องใส่** ชื่อ stack (ตัวเล็ก) |
   | Variable | `IMAGE_REGISTRY` | ไม่ใส่ก็ได้ ค่าเริ่มต้น `ghcr.io/picthaisky` |
   | Variable | `APP_FRONTEND_BASE_URL`, `APP_ADMIN_BASE_URL` | ที่อยู่ https สาธารณะของเว็บทั้งสอง |
   | Variable | `BACKEND_PORT`, `FRONTEND_PORT`, `ADMIN_FRONTEND_PORT` | ไม่ใส่ก็ได้ (8080, 8810, 8811) |
   | Variable | `STACK_SUBNET` | ไม่ใส่ก็ได้ (`172.30.4.0/24`) |

3. ไปที่ **Actions → Create Portainer stack → Run workflow** (ใส่ `image_tag` เป็น `latest` หรือ `sha-...` ที่มีอยู่แล้วบน GHCR)
4. ตัวแปรอื่น (SMTP, Omise, VAPID, สำรองข้อมูล ฯลฯ) ใส่ต่อใน Portainer ที่ stack → Environment variables แล้วกด **Update the stack**

Workflow นี้ไม่แก้ stack ที่มีอยู่แล้ว ถ้ามี stack ชื่อเดียวกัน หรือมี stack ที่ deploy จาก repo นี้อยู่แล้ว จะหยุดพร้อมข้อความแจ้ง
ถ้าติ๊ก `enable_webhook` จะสร้าง webhook ด้วย แต่**ไม่พิมพ์ URL ลง log** (ใครมี URL ก็สั่ง redeploy ได้) ให้คัดลอกจากหน้า stack ใน Portainer

## ขั้นที่ 4: ตั้งค่าการ deploy อัตโนมัติ

**ถ้ายังไม่ได้ตั้งค่า** (ไม่มีทั้ง `PORTAINER_API_KEY` และ `PORTAINER_WEBHOOK_URL`) workflow Deploy build และ push image ตามปกติแต่**ไม่แตะ stack ที่รันอยู่**
run ไม่ fail แต่มีคำเตือนและ job ชื่อ **"Nothing was deployed"** run สีเขียวแบบนี้พิสูจน์แค่ว่า image ถูกสร้าง ไม่ได้บอกว่า production รันเวอร์ชันใด
(หน้า Deployments ของ GitHub อาจแสดงว่า deploy ไป `production` แล้ว เพราะ job ใช้ environment นั้น ให้ดูจาก job และ `/api/health` แทน)

**ถ้าตั้งค่าแล้ว** run เป็นสีเขียวได้เมื่อ deploy สำเร็จและ `/api/health` รายงาน tag ของ commit นั้นเท่านั้น ความผิดพลาดหรือเวอร์ชันที่ยืนยันไม่ได้ทำให้ run fail
ต้องตั้ง Variable `HEALTH_URL` (เช่น `https://<โดเมน>/api/health`) ด้วย ถ้าไม่ตั้ง workflow จะ **fail ก่อน redeploy** เพราะจะยืนยันผลไม่ได้
backend รายงานเวอร์ชันใน header `X-App-Version` (`deploy/portainer.mjs` อ่าน header ก่อน แล้วจึงอ่าน `version` ใน JSON แบบ product อื่น และไม่ยอมรับคำตอบที่ไม่มีเวอร์ชัน)
`/api/health` รายงานเวอร์ชันของ backend เท่านั้น workflow ยังยืนยันเวอร์ชันของเว็บทั้งสองไม่ได้ (ทั้งสามใช้ tag เดียวกันเสมอ)

ใน environment `production` ของ GitHub เลือกแบบใดแบบหนึ่ง

| แบบ | ต้องตั้ง | ผล |
| --- | --- | --- |
| **API (แนะนำ)** | Secret `PORTAINER_URL`, `PORTAINER_API_KEY` (และ Variable `PORTAINER_STACK_NAME` ถ้าชื่อ stack ไม่ใช่ `senic-billing-next`, หรือ `PORTAINER_STACK_ID` ถ้ามีหลาย stack ชื่อเดียวกัน) | Stack ถูกตรึงไว้ที่ image ของ commit นั้น (`IMAGE_TAG=sha-...`) ตัวแปรอื่นของ stack ถูกส่งกลับไปตามเดิม รู้แน่ชัดว่ารันเวอร์ชันไหน |
| **Webhook** | Secret `PORTAINER_WEBHOOK_URL` | Portainer redeploy ด้วย `IMAGE_TAG` ที่ stack ตั้งไว้ (`latest` = build ล่าสุด) ไม่ต้องให้ API key กับ GitHub |

ตารางการตัดสินใจของขั้น "Is there anything to deploy to?" (`node deploy/portainer.mjs preflight`):

| สิ่งที่ตั้งไว้ | ผล |
| --- | --- |
| ไม่มีอะไรเลย | ผ่าน และมี job "Nothing was deployed" |
| `PORTAINER_URL` อย่างเดียว | **fail** (ตั้งไว้ครึ่งเดียว) |
| `PORTAINER_API_KEY` แต่ไม่มี `PORTAINER_URL` | **fail** |
| API หรือ webhook แต่ไม่มี `HEALTH_URL` | **fail** ก่อน redeploy |
| API หรือ webhook และ `HEALTH_URL` | deploy แล้วรอ `/api/health` |

**API: สิ่งที่ `deploy` ปฏิเสธโดยไม่ส่งอะไรไปที่ Portainer** (ไม่มีอะไรถูก deploy):
tag ที่ไม่ใช่ `sha-` ตามด้วย hex 12 ตัว, stack ที่ไม่ได้สร้างจาก Git, stack ที่ compose path ไม่ใช่ `deploy/docker-compose.yml`
หรือมี additional path นอก `deploy/` (ดู "ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)"), stack ที่ Portainer ตอบมาโดยไม่มีตัวแปร (ส่งกลับไปจะลบค่าลับทั้งหมด),
stack สองตัวชื่อเดียวกัน, คำตอบที่เป็น redirect (ไม่ตาม เพราะจะส่ง key ไปที่อื่น) และคำตอบที่ไม่ใช่ JSON ของ Portainer

**ปฏิเสธ กับ ไม่รู้ผล ต่างกัน:**

| สิ่งที่เกิด | ผลของขั้น "Redeploy the stack" |
| --- | --- |
| ติดต่อ Portainer ไม่ได้ หรือ Portainer ตอบ error (เช่น 409 มี deploy อื่นค้างอยู่, 403 key ไม่มีสิทธิ์) | **fail**: ไม่มีอะไรถูก deploy คำตอบของ Portainer แสดงใน log (ไม่มี key หรือค่าของตัวแปร) |
| ส่งคำขอไปแล้ว แต่ไม่มีคำตอบภายในเวลา, connection ขาด, หรือ gateway หน้า Portainer ตอบ 502/504 | **ไม่รู้ผล**: การ deploy อาจกำลังทำหรือเสร็จแล้ว ขั้นนี้เตือนแล้วให้ขั้น "Wait for the new version" ตัดสินจาก `/api/health` |
| Portainer ตอบสำเร็จ | ไปขั้นถัดไป ซึ่งผ่านเมื่อ `/api/health` รายงาน tag นี้เท่านั้น |

**เมื่อเห็นคำว่า "outcome is unknown" ให้ดู stack ใน Portainer ก่อน deploy ซ้ำหรือ rollback** เพราะอาจมีการ deploy ค้างอยู่
Portainer ตอบเมื่อ redeploy เสร็จ ซึ่งรวมการดึง image สามตัว dump ฐานข้อมูล และตั้งค่า storage จึงรอได้นานถึง 15 นาที ปรับได้ด้วย Variable (วินาที):
`DEPLOY_TIMEOUT_SECONDS` (รอคำตอบของ Portainer ค่าเริ่มต้น 900) และ `HEALTH_TIMEOUT_SECONDS` (รอเวอร์ชันใหม่ ค่าเริ่มต้น 600)

แบบ Webhook: เปิด **GitOps updates** ใน stack เลือก Mechanism เป็น **Webhook** เปิด **Re-pull image** แล้วคัดลอกลิงก์มาใส่ใน secret
URL นี้คือกุญแจ ใครมีก็สั่ง redeploy ได้ script ไม่พิมพ์มันลง log เอกสารของ Portainer บางหน้าระบุว่า stack webhook เป็นของ Business Edition
ถ้าใช้ Community Edition ให้ลองก่อนว่าใช้ได้ หรือใช้แบบ API แบบ Webhook ใช้ `IMAGE_TAG` ที่ stack ตั้งไว้ ถ้า stack ตรึงเป็นค่าอื่นที่ไม่ใช่ `latest` เวอร์ชันจะไม่ตรงและ run จะ fail

เลือกวิธีเดียว ถ้าใช้ GitHub ให้**ปิด GitOps polling** ใน Portainer (script เตือนใน log ถ้ายังเปิดอยู่)
ถ้าต้องการให้มีคนอนุมัติก่อน deploy ให้เพิ่ม **Required reviewers** ใน environment `production`

`node deploy/portainer.mjs deploy` แล้วตามด้วย `wait-healthy` ใช้จากเครื่องใดก็ได้ที่เรียก Portainer ได้ โดยตั้งตัวแปรชุดเดียวกับใน workflow

## การใช้งานประจำ

- **Deploy**: merge เข้า `main` (เฉพาะเมื่อแก้ `backend/`, `frontend/`, `admin-frontend/`, `contracts/`, `deploy/` หรือ workflow) หรือกด **Run workflow** ที่ Actions → Deploy
- **ดูว่ารันเวอร์ชันไหน**: `curl -s -o /dev/null -D - https://<โดเมน>/api/health | grep -i x-app-version`
- **ลำดับตอน deploy**: Compose ตรวจตัวแปรที่ต้องมี → `senic-backup-before-deploy` dump ฐานข้อมูล → `senic-minio-setup` ทำให้ทุก bucket เป็น private → backend รุ่นใหม่ start (และ migrate ฐานข้อมูล) → เว็บทั้งสอง
- **ถ้า dump หรือการตั้งค่า storage fail backend ถูกหยุดไว้** Compose ลบ container ของ backend เดิมไปแล้ว Billing จึงหยุดจนกว่าจะแก้สาเหตุแล้ว deploy ใหม่ ฐานข้อมูลยังไม่ถูกแตะ อ่านสาเหตุ:

  ```bash
  docker logs senic-backup-before-deploy
  docker logs senic-minio-setup
  ```

  | log บอกว่า | สาเหตุ | ทำอย่างไร |
  | --- | --- | --- |
  | `password authentication failed` | `DB_PASSWORD` ไม่ใช่รหัสที่ฐานข้อมูลมี | "เปลี่ยนรหัสผ่านและกุญแจ" ข้อ 1 แล้ว redeploy |
  | `storage setup FAILED: MinIO did not accept the credentials` | MinIO ยังไม่ขึ้น หรือตัวแปร storage ไม่ตรงกับที่ MinIO start | ดู `docker logs senic-minio` แล้ว redeploy ทั้ง stack |
  | `storage setup FAILED: bucket ... still has a public rule` หรือ `can still be listed` | ลบกฎไม่สำเร็จ | อย่า start backend เอง ใช้ "เข้าฐานข้อมูลและ MinIO เพื่อดูแลระบบ" ดู bucket ลบกฎ แล้ว redeploy |

- container ที่รันครั้งเดียวแล้ว fail อาจไม่ทำให้ Portainer แสดงสีแดง ตรวจเสมอด้วย `docker ps -a --filter name=senic- --format 'table {{.Names}}\t{{.Status}}'`
- **Rollback**: ดูหัวข้อ "Rollback"
- **สำรองและกู้คืน**: ดูหัวข้อ "สำรองและกู้คืนฐานข้อมูล"
- **Log ของ backend**: Portainer → container `senic-backend` → Logs หรือ `docker logs senic-backend` ค้นบรรทัด `crit:` และ `fail:`

### พอร์ตที่เปิดออก host

- เว็บสองตัว (8810, 8811) เปิดทุก interface เป็นค่าเริ่มต้น `FRONTEND_BIND` และ `ADMIN_FRONTEND_BIND` จำกัดได้
- backend (8080) เปิดที่ `127.0.0.1` เท่านั้น nginx ของเว็บทั้งสองส่งต่อ `/api/` และ `/hubs/` ให้ภายใน Docker
  ตั้ง `BACKEND_BIND` (ที่อยู่หนึ่งของ server หรือ `0.0.0.0`) เฉพาะเมื่อ reverse proxy อยู่เครื่องอื่นหรืออยู่ใน container อื่นที่ต่อพอร์ตนี้ และปิดพอร์ตนี้จากที่อื่นด้วย firewall
  ทางที่ดีกว่าคือชี้ proxy ไปที่พอร์ตเว็บ
- **พอร์ต 8080 ชนกับ POS บน host เดียวกัน**: พอร์ตเว็บเริ่มต้นของ Senic POS (`WEB_PORT`) ก็คือ 8080 สอง stack publish host port เดียวกันไม่ได้ ไม่ว่าจะ bind ที่อยู่ใด
  (`0.0.0.0:8080` รวม `127.0.0.1:8080`) บน host ที่รันทั้งคู่ ให้ตั้ง `BACKEND_PORT` เป็นพอร์ตว่าง (หรือเปลี่ยน `WEB_PORT` ของ POS) ก่อน deploy ไม่เช่นนั้น stack ที่ deploy ทีหลังจะ start ไม่ได้
- PostgreSQL, MinIO และพอร์ต 8081 ไม่ publish เลย ตรวจจากเครื่องอื่นที่ไม่ใช่ server (ใช้พอร์ตจริงถ้าต่างจากค่าเริ่มต้น):

  ```bash
  for p in 5432 9080 9081 8080 8081; do nc -z -w 3 <ที่อยู่ server> $p && echo "$p OPEN" || echo "$p closed"; done
  ```

  พอร์ตของ Docker ผ่าน firewall ของ host เช่น ufw ได้ ให้ปิดที่ firewall ของผู้ให้บริการด้วย

### เข้าฐานข้อมูลและ MinIO เพื่อดูแลระบบ

ไม่ต้อง publish พอร์ต:

```bash
docker exec -it senic-db sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
```

เมื่อเครื่องมือต้องใช้พอร์ต ให้เพิ่ม `deploy/docker-compose.admin.yml` ใน stack (Portainer: **Additional paths** ของ stack, command line: `-f deploy/docker-compose.yml -f deploy/docker-compose.admin.yml`)
ไฟล์นี้เปิด PostgreSQL (`DB_PORT`, 5432), MinIO API (`MINIO_API_PORT`, 9080) และ MinIO console (`MINIO_CONSOLE_PORT`, 9081) ที่ `127.0.0.1` ของ server เท่านั้น
จากเครื่องอื่นใช้ SSH tunnel เช่น `ssh -L 5432:127.0.0.1:5432 <user>@<server>` เสร็จแล้วเอาไฟล์ออกจาก stack

ดูหรือแก้กฎของ bucket ด้วย MinIO console ผ่าน tunnel แบบเดียวกัน login ด้วย `MINIO_ROOT_USER` / `MINIO_ROOT_PASSWORD`

บล็อกที่เพิ่มใน nginx ภายหลัง (เช่นปิดบางส่วนของ `/api/`) ต้องไม่สนตัวพิมพ์ `location ~* ^/api/<name>(/|$) { return 404; }`
เพราะ backend จับคู่ path โดยไม่สนตัวพิมพ์ และให้แคบพอที่จะไม่ปิด callback ของการชำระเงิน

### ขนาด log ของ container

ทุก container เก็บ log ไม่เกิน 5 ไฟล์ ไฟล์ละ 10 MB (`LOG_DRIVER`, `LOG_MAX_SIZE`, `LOG_MAX_FILE`)

- ตรวจ driver ของ server ด้วย `docker info --format '{{.LoggingDriver}}'`: ได้ `json-file` ไม่ต้องทำอะไร, ได้ `local` ให้ตั้ง `LOG_DRIVER=local`
  ได้ค่าอื่น (เช่น `journald`, `syslog`) แปลว่า server ส่ง log ไปที่อื่น: ตัวเลือกขนาดใช้กับ driver นั้นไม่ได้ ให้เอา `logging: *logging` ออกจากทุก service แล้วจำกัดขนาดที่ปลายทางแทน
- มีผลเมื่อ container ถูกสร้างใหม่ ตรวจด้วย `docker inspect senic-backend --format '{{json .HostConfig.LogConfig}}'`

## ตรวจ production หลัง deploy

Billing ยังไม่มี smoke test อัตโนมัติ (POS มี `deploy/smoke-test.mjs`) workflow ยืนยันเฉพาะเวอร์ชันของ backend ให้ตรวจด้วยมือหลัง deploy ที่เปลี่ยน stack:

จากเครื่องที่**ไม่ใช่** server:

1. เปิดเว็บทั้งสองได้และ login ได้ อัปโหลดไฟล์แนบในเอกสารทดสอบแล้วดาวน์โหลดกลับ เปิด PDF ของเอกสาร (ใช้โลโก้จาก storage)
2. health ตอบ 200 และบอก build:

   ```bash
   curl -s -o /dev/null -D - https://<โดเมน>/api/health | grep -i -E '^HTTP|x-app-version'
   ```

3. พอร์ตที่ต้องปิดยังปิดอยู่ (คำสั่ง `nc` ในหัวข้อ "พอร์ตที่เปิดออก host")

บน server:

4. storage ปฏิเสธคำขอที่ไม่มี credential (403 ทั้งสอง bucket):

   ```bash
   docker exec senic-minio sh -c 'for b in senic-billing senic-billing-logos; do curl -s -o /dev/null -w "$b %{http_code}\n" http://localhost:9000/$b/; done'
   ```

5. มี dump ก่อน deploy และ dump ตามเวลา: `docker exec senic-backup ls -l /backups`
6. สถานะของทุก container: `docker ps -a --filter name=senic- --format 'table {{.Names}}\t{{.Status}}'`
7. log ของ backend ไม่มีบรรทัด `crit:` หรือ `fail:` ใหม่ (`docker logs --since 15m senic-backend 2>&1 | grep -E 'crit:|fail:'`)
   ถ้าเห็น `Minio:AccessKey and Minio:SecretKey ... are not both set` แปลว่า storage ใช้ไม่ได้ (ไม่ควรเกิดเมื่อ stack ตั้งตัวแปร MinIO ครบ)

## สำรองและกู้คืนฐานข้อมูล

| ข้อมูล | อยู่ที่ | สำเนาใน server | สำเนานอก server (เมื่อเปิด) |
| --- | --- | --- | --- |
| ฐานข้อมูล | volume `senic-pgdata` | dump ใน volume `senic-db-backups`: ทุก `BACKUP_INTERVAL_HOURS` (24) ชั่วโมง เก็บ `BACKUP_KEEP_DAYS` (14) วัน และก่อน deploy ทุกครั้ง เก็บ `BACKUP_KEEP_PREDEPLOY` (5) ไฟล์ล่าสุด | ทุก dump ที่เสร็จ ใต้ `database/` เก็บ `BACKUP_OFFSITE_KEEP_DAYS` (90) วัน, `0` = ตลอด |
| ไฟล์แนบและโลโก้ | MinIO, volume `senic-minio-data` | **ไม่มี** | ทุก bucket อ่านผ่าน API ของ MinIO ใต้ `objects/<bucket>/` ไม่ถูกลบที่ปลายทาง |
| App_Data (ไฟล์ที่ backend เก็บบนดิสก์) | volume `senic-app-data` | **ไม่มี** | ใต้ `app-data/` ไม่ถูกลบที่ปลายทาง |

| ไฟล์ | เกิดเมื่อ | เก็บไว้ |
| --- | --- | --- |
| `predeploy-<เวลา UTC>-<IMAGE_TAG>.dump` | ทุกครั้งที่ deploy ก่อน backend รุ่นใหม่ start และ migrate | 5 ไฟล์ล่าสุด |
| `scheduled-<เวลา UTC>.dump` | ทุก 24 ชั่วโมง | 14 วัน |
| `manual-*.dump` | สั่งเอง | ไม่ถูกลบอัตโนมัติ |

- dump ถูกเขียนด้วยชื่อชั่วคราว อ่านกลับเพื่อตรวจ แล้วจึงเปลี่ยนชื่อ ไฟล์ที่ลงท้าย `.dump` จึงครบเสมอ
- ถ้าการสำรองก่อน deploy ล้มเหลว backend รุ่นใหม่จะไม่ start (ไม่มีข้อมูลสำรอง ก็ไม่ migrate)
- **dump ใน server อยู่บนดิสก์เดียวกับฐานข้อมูล** ป้องกันการ deploy ที่ผิดพลาดหรือการลบผิด **ไม่**ป้องกันการเสีย server จนกว่าจะเปิดสำเนานอก server **ไฟล์แนบไม่มีสำเนาเลย** ให้เปิด
- dump มีข้อมูลลูกค้าทั้งหมด ใครอ่าน volume สำรองหรือ bucket ปลายทางได้ก็อ่านข้อมูลได้ จำกัดสิทธิ์ทั้งสองที่
- `senic-backup` เป็น `unhealthy` เมื่อ dump ตามเวลาล่าสุดช้าเกินสองชั่วโมง `senic-backup-offsite` เป็น `unhealthy` เมื่อไม่มีการคัดลอกครบสำเร็จใน 30 นาที
  (เป็น `healthy` ขณะที่ปิดอยู่ จึงต้องอ่าน log บรรทัดแรกด้วย) **ไม่มีอะไรส่งแจ้งเตือนเอง** ให้เพิ่ม health ของสอง container นี้และพื้นที่ดิสก์ในระบบเฝ้าระวังของ server

สั่ง dump เอง:

```bash
docker exec senic-backup sh -c 'f=/backups/manual-$(date -u +%Y%m%dT%H%M%SZ); pg_dump -Fc -f "$f.partial" \
  && pg_restore --list "$f.partial" > /dev/null && mv "$f.partial" "$f.dump" && echo "written: $f.dump"'
docker exec senic-backup ls -lh /backups
docker cp senic-backup:/backups/<ไฟล์>.dump .
```

### เก็บสำเนานอก server

Container `senic-backup-offsite` คัดลอก dump, App_Data และไฟล์ทุก bucket ไปยังที่เก็บแบบ S3 (AWS S3, Cloudflare R2, Wasabi, MinIO อีกเครื่อง ฯลฯ) ทุก 5 นาที
**ปิดอยู่จนกว่าจะตั้ง `BACKUP_S3_BUCKET`** สร้าง bucket (private, ไม่ใช่บน server นี้) และ access key ที่อ่าน เขียน และลบได้เฉพาะ bucket นั้น แล้วตั้งใน stack และ redeploy:

| ตัวแปร | ค่า |
| --- | --- |
| `BACKUP_S3_BUCKET` | ชื่อ bucket ว่าง = ปิด |
| `BACKUP_S3_PREFIX` | โฟลเดอร์ใน bucket ค่าเริ่มต้น `senic-billing` แต่ละการติดตั้งใช้ชื่อของตัวเอง |
| `BACKUP_S3_PROVIDER` | ชื่อผู้ให้บริการของ rclone: `AWS`, `Cloudflare`, `Wasabi`, `Minio`, `Other` |
| `BACKUP_S3_ENDPOINT`, `BACKUP_S3_REGION` | ตามที่ผู้ให้บริการกำหนด |
| `BACKUP_S3_ACCESS_KEY_ID`, `BACKUP_S3_SECRET_ACCESS_KEY` | access key |
| `BACKUP_OFFSITE_KEEP_DAYS` | ลบ dump ที่ปลายทางที่เก่ากว่านี้ `0` = เก็บตลอด (ไฟล์แนบและ App_Data ไม่ถูกลบ) |

ยืนยัน: `docker logs senic-backup-offsite` ต้องขึ้น `copying backups to offsite:...` แล้วตามด้วยรายการที่คัดลอก การคัดลอกที่ fail ลองใหม่ทุก 5 นาที

ระยะเวลาเก็บ: บัญชีและเอกสารภาษีมีข้อกำหนดเก็บตามกฎหมาย ส่วน dump มีข้อมูลส่วนบุคคล ระยะเวลาที่ถูกต้องเป็นการตัดสินใจของเจ้าของระบบ (หัวข้อ "เรื่องที่เจ้าของระบบยังต้องตัดสินใจ")

### กู้คืน

การกู้คืนแทนที่ข้อมูลใหม่ด้วยข้อมูลเก่า ต้องได้รับอนุมัติจากเจ้าของระบบ และจดไว้ว่าอะไรหาย (ทุกอย่างที่บันทึกหลังเวลาของ dump)
ขั้นตอนเหมือนกันทั้งบน server เดิมและเครื่องใหม่ บนเครื่องใหม่ให้สร้าง stack ด้วยตัวแปรชุดเดิมก่อน (จะได้ฐานข้อมูลเปล่า) แล้วทำต่อที่นี่

ขั้น 2 และ 3 ต้องรันใน terminal เดียวกัน เพราะขั้น 3 ใช้ `FILE` ที่ขั้น 2 ตั้ง

1. หยุด backend เพื่อไม่ให้มีการเขียน: `docker stop senic-backend` **ปล่อยให้หยุดจนกว่าขั้น 3 จะพิมพ์ `database restored`** ถ้า start ก่อน อาจเติมฐานข้อมูลเปล่า
2. เลือก dump แล้วใส่ชื่อใน `FILE` ทั้งสองกรณี

   dump ที่อยู่บน server (กรณีปกติ):

   ```bash
   docker exec senic-backup ls -l /backups
   FILE=<ชื่อ dump เช่น scheduled-20260101T000000Z.dump>
   ```

   ถ้า server เดิมเสีย ดูรายการที่ปลายทางแล้วดึงกลับมา:

   ```bash
   docker exec senic-backup-offsite sh -c 'rclone lsf "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/database"'
   FILE=<ชื่อ dump>
   docker exec -e FILE="$FILE" senic-backup-offsite sh -c 'rclone copy "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/database" /tmp/restore-db --include "$FILE"'
   docker exec -e FILE="$FILE" senic-backup-offsite sh -c 'cat "/tmp/restore-db/$FILE"' \
     | docker exec -i -e FILE="$FILE" senic-backup sh -c 'cat > "/backups/$FILE" && pg_restore --list "/backups/$FILE" > /dev/null && echo "dump is readable"'
   ```

3. กู้ฐานข้อมูล คำสั่งตรวจก่อนว่า `FILE` เป็น dump ที่อ่านได้ ถ้าไม่ใช่จะไม่เปลี่ยนอะไรเลย จากนั้นเก็บฐานข้อมูลปัจจุบันไว้ในชื่ออื่น (`<ชื่อ>_before_restore`) เพื่อให้ย้อนได้:

   ```bash
   docker exec -e FILE="$FILE" senic-backup sh -c '
     if [ -z "$FILE" ] || [ ! -f "/backups/$FILE" ] || ! pg_restore --list "/backups/$FILE" > /dev/null; then
       echo "NOT restored, nothing was changed: FILE is not set, or is not a readable dump in /backups"; exit 1
     fi
     psql -d postgres -q -v ON_ERROR_STOP=1 \
         -c "ALTER DATABASE \"$PGDATABASE\" RENAME TO \"${PGDATABASE}_before_restore\"" \
       || { echo "NOT restored, nothing was changed: the database could not be renamed"; exit 1; }
     createdb "$PGDATABASE" \
       && pg_restore --no-owner --exit-on-error -d "$PGDATABASE" "/backups/$FILE" \
       && echo "database restored" \
       || { echo "NOT restored. The data is safe in ${PGDATABASE}_before_restore. Run the undo command before anything else."; exit 1; }'
   ```

   อ่านบรรทัดสุดท้ายที่พิมพ์ออกมา:

   - `database restored`: ไปขั้น 4
   - `NOT restored, nothing was changed`: แก้สาเหตุแล้วรันซ้ำ ถ้าการเปลี่ยนชื่อบอกว่าฐานข้อมูลยังถูกใช้ แปลว่ายังมีบางอย่างต่ออยู่ ตรวจว่า backend หยุดแล้ว
     ถ้าบอกว่า `..._before_restore` มีอยู่แล้ว แปลว่าครั้งก่อนค้างกลางทาง ให้รันคำสั่งย้อนกลับด้านล่างก่อน
   - `NOT restored. The data is safe in ...`: ฐานข้อมูลที่ใช้ชื่อจริงตอนนี้ว่างหรือไม่ครบ **ห้าม start backend** รันคำสั่งย้อนกลับ แล้วเลือก dump อื่นหรือหาสาเหตุ แล้วทำขั้นนี้ใหม่

   **ย้อนกลับ (undo)** คืนฐานข้อมูลให้เหมือนก่อนขั้น 3 ทุกประการ คำสั่งนี้ลบฐานข้อมูลที่กู้มา (หรือกู้ไม่ครบ) จึงใช้เมื่อต้องการข้อมูลเดิมกลับเท่านั้น และไม่ทำอะไรถ้าไม่มีสำเนาที่เก็บไว้:

   ```bash
   docker exec senic-backup sh -c '
     if ! psql -d postgres -Atq -c "SELECT datname FROM pg_database" | grep -qx "${PGDATABASE}_before_restore"; then
       echo "nothing to undo: there is no ${PGDATABASE}_before_restore"; exit 1
     fi
     dropdb --if-exists "$PGDATABASE" \
       && psql -d postgres -q -v ON_ERROR_STOP=1 \
            -c "ALTER DATABASE \"${PGDATABASE}_before_restore\" RENAME TO \"$PGDATABASE\"" \
       && echo "undone: the database is as it was before the restore"'
   ```

   หลังเห็น `undone` จะทำขั้น 3 ใหม่ด้วย dump อื่น หรือ `docker start senic-backend` เพื่อกลับมาให้บริการด้วยข้อมูลเดิมก็ได้
4. กู้ไฟล์แนบผ่าน API ของ MinIO (เฉพาะเมื่อหาย):

   ```bash
   docker exec senic-backup-offsite sh -c 'rclone copy "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/objects" storage: -v'
   ```

5. กู้ App_Data (เฉพาะเมื่อหาย):

   ```bash
   docker exec senic-backup-offsite sh -c 'rclone copy "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/app-data" /tmp/restore-app-data \
     && tar -C /tmp/restore-app-data -cf - .' | docker cp - senic-backend:/app/App_Data
   ```

6. หลังขั้น 3 พิมพ์ `database restored` แล้วเท่านั้น: ทำให้ storage เป็น private แล้ว start backend:

   ```bash
   docker start -a senic-minio-setup
   docker start senic-backend
   ```

7. ตรวจ `/api/health`, login, เปิดเอกสารที่มีไฟล์แนบ และ PDF ที่มีโลโก้
8. ฐานข้อมูลเก่าเท่ากับ dump แต่ไฟล์ที่ปลายทางอาจใหม่กว่า ไฟล์ที่อัปโหลดหลัง dump ไม่มีเอกสารชี้ถึง ไม่เป็นปัญหา เอกสารใน dump หาไฟล์ของตัวเองเจอเสมอเพราะปลายทางไม่ลบไฟล์
9. เมื่อแน่ใจแล้ว ลบสำเนาที่เก็บไว้: `docker exec senic-backup sh -c 'dropdb "${PGDATABASE}_before_restore"'`
   ก่อนหน้านั้นคำสั่งย้อนกลับของขั้น 3 ยังใช้ได้ และการกู้ครั้งที่สองจะถูกปฏิเสธ (ชื่อที่เก็บไว้ถูกใช้แล้ว)

backend รุ่นเก่ารันบนฐานข้อมูลที่ migration รุ่นใหม่ลบบางอย่างออกไม่ได้ ให้กู้ dump คู่กับรุ่นที่เขียนมัน (`predeploy-...-<tag>.dump` บอกรุ่นที่กำลังจะถูกแทน) แล้วค่อยเดินหน้าอีกครั้ง

**ซ้อม**ขั้นตอนนี้บน server ทดสอบด้วยที่เก็บนอก server ของตัวเองก่อนต้องใช้จริง สิ่งที่ซ้อมแล้วและยังไม่ได้ซ้อมอยู่ในหัวข้อ "ข้อจำกัดที่ควรรู้"

## Rollback

มีสามอย่างที่ต่างกัน เลือกให้ถูก:

1. **ปิดการบังคับสิทธิ์จาก platform** (`PLATFORM_ENFORCE_ENTITLEMENTS=false`) เปลี่ยนว่าใครเป็นผู้ตัดสินแพ็กเกจ ไม่ได้ย้อนรุ่น
2. **กลับไปใช้ image รุ่นก่อน**:
   1. ใน Portainer แก้ตัวแปร `IMAGE_TAG` ของ stack เป็น tag ของรุ่นก่อน (`sha-...` ดูได้จาก summary ของ run Deploy หรือจากชื่อไฟล์ `predeploy-*`) แล้วกด **Pull and redeploy**
      image ทั้งสามเปลี่ยนพร้อมกัน และมี dump ก่อนเสมอ
   2. ตรวจว่า `X-App-Version` เป็นรุ่นเก่าแล้ว และทำ "ตรวจ production หลัง deploy"
   3. Revert commit ที่มีปัญหาใน `main` ด้วย ไม่เช่นนั้นการ deploy ครั้งถัดไป (แบบ API จะตั้ง `IMAGE_TAG` ใหม่) จะนำรุ่นที่มีปัญหากลับมา
   - **ห้าม rollback ด้วยการ redeploy `latest`** เพราะจะได้รุ่นใหม่ล่าสุดกลับมา
   - image ที่ build ก่อน operations release ไม่มี tag `sha-...` ให้ใช้ digest ที่จดไว้ตาม `docs/security-release-notes.md` (หัวข้อ 6)
     stack ยังส่งค่าเชื่อมต่อแบบเดิม (`ConnectionStrings__DefaultConnection`) ให้ image รุ่นเก่า start ได้ ถ้ารหัสผ่านฐานข้อมูลไม่มี `;`
3. **กู้ฐานข้อมูล** (หัวข้อ "กู้คืน") เสียข้อมูลที่บันทึกหลัง dump ต้องได้รับอนุมัติจากเจ้าของระบบ

**Rollback ไม่ย้อนฐานข้อมูล** รุ่นเก่าทำงานกับฐานข้อมูลที่ migrate ไปแล้ว ซึ่งใช้ได้ตราบที่ทำตามกติกาด้านล่าง
ถ้ารุ่นใหม่ทำข้อมูลเสีย ให้กู้จากไฟล์ `predeploy-*` ของการ deploy ครั้งนั้น โดยยอมเสียข้อมูลที่เกิดหลังจากนั้น

**อย่ากลับไปใช้ไฟล์ stack จากก่อน operations release** ไฟล์นั้นเปิดพอร์ตของฐานข้อมูลและ storage ทุก interface และตั้ง bucket ไฟล์แนบเป็น public ทุกครั้งที่ deploy

ถ้า proxy เข้า backend ไม่ได้หลัง deploy เป็นกรณี `BACKEND_BIND` ในหัวข้อ "พอร์ตที่เปิดออก host" ตั้งตัวแปรแล้ว redeploy ไม่ต้อง rollback

ห้ามใช้ `docker compose down -v` ในทุกกรณี: มันลบ volume ข้อมูลและ volume สำรอง

### กติกาของ migration

backend migrate ฐานข้อมูลเองตอน start Migration ทุกตัวต้องทำให้ **โค้ดรุ่นก่อนหน้าหนึ่งรุ่นยังทำงานได้กับฐานข้อมูลใหม่** เพื่อให้ rollback ได้โดยไม่ต้องกู้ข้อมูล

- **ทำได้ในรุ่นเดียว:** เพิ่มตาราง, เพิ่มคอลัมน์ที่เป็น null ได้หรือมีค่าเริ่มต้น, เพิ่ม index
- **ต้องแบ่งเป็นสองรุ่น:** ลบหรือเปลี่ยนชื่อคอลัมน์หรือตาราง, เปลี่ยนชนิดข้อมูล, เพิ่ม `NOT NULL` ให้คอลัมน์เดิม
  รุ่นแรกให้โค้ดเลิกใช้ของเก่า (และเขียนทั้งของเก่าและใหม่ถ้าจำเป็น) รุ่นถัดไปจึงลบของเก่า
- **Migration ที่อยู่ใน `main` แล้วห้ามแก้ เปลี่ยนชื่อ สร้างใหม่ หรือลบ** รวมไฟล์ `.Designer.cs` (ยกเว้น model snapshot) ให้เพิ่มตัวใหม่เสมอ
  และ id ของตัวใหม่ต้องมาหลังทุกตัวที่ publish แล้ว CI ตรวจทุก pull request เทียบกับ `main` และทุก push เทียบกับ commit ก่อนหน้า (job `migrations`)
  รันเองก่อน push ได้: `node deploy/check-migrations.mjs` (ต้องมี `origin/main` ในเครื่อง)
- Migration ที่แก้ข้อมูลจำนวนมากให้ทดสอบกับสำเนาของข้อมูลจริงก่อน เพราะ backend จะไม่รับงานจนกว่า migration จะจบ

## Portainer ที่เข้าจากอินเทอร์เน็ตไม่ได้

ถ้า GitHub Actions เรียก Portainer ไม่ได้ มี 2 ทาง:

- ใช้ self-hosted runner ในเครือข่ายเดียวกับ Portainer (แก้ `runs-on` ของ job `deploy` ใน `.github/workflows/deploy.yml`)
- ไม่ต้องให้ GitHub เรียกเข้ามา: ใน stack เปิด **GitOps updates** เลือก Mechanism เป็น **Polling** เปิด **Re-pull image** และ **Force redeployment**
  Portainer จะดึงไฟล์และ image `latest` เองตามรอบเวลา วิธีนี้ไม่ต้องตั้ง secret ของ Portainer ใน GitHub run จะมี job "Nothing was deployed"
  ซึ่งหมายถึง GitHub ไม่ได้ deploy ให้ตรวจเวอร์ชันที่รันอยู่จาก `/api/health` เอง (stack ต้องตั้ง `IMAGE_TAG=latest`)

## ทดสอบ stack ในเครื่อง

```bash
# network ที่ stack ใช้ร่วม (ครั้งเดียว)
docker network create --subnet 172.30.0.0/24 senic-internal

# build image ด้วยชื่อที่ stack ใช้
docker build --build-arg APP_VERSION=local -t ghcr.io/picthaisky/senic-billing-next-backend:local backend
docker build -t ghcr.io/picthaisky/senic-billing-next-frontend:local frontend
docker build -t ghcr.io/picthaisky/senic-billing-next-admin-frontend:local admin-frontend

# คัดลอก deploy/stack.env.example เป็นไฟล์นอก repo ใส่ค่าของตัวเอง และตั้ง IMAGE_TAG=local
# ใช้ชื่อ project ของตัวเอง (-p) และพอร์ตที่ไม่ชนกับของอื่นในเครื่อง
docker compose -p billing-local --env-file /path/to/stack.env -f deploy/docker-compose.yml up -d --wait

# เลิกใช้และลบข้อมูลของ stack ทดสอบนี้ (ห้ามใช้กับ production)
docker compose -p billing-local --env-file /path/to/stack.env -f deploy/docker-compose.yml down -v
```

ชื่อ container ตายตัว stack ทดสอบจึงรันพร้อมกับ stack อื่นของ Billing ในเครื่องเดียวกันไม่ได้
**ต้องใส่ `-p` เสมอ** ถ้าไม่ใส่ Compose ใช้ชื่อโฟลเดอร์ของไฟล์ (`deploy`) เป็นชื่อ project ได้ volume ชุดใหม่ (`deploy_senic-pgdata`, ...)

ตรวจไฟล์ deploy โดยไม่ start อะไร (ต้องมี docker CLI ไม่ต้องมี daemon):

```bash
node deploy/check-tracked-files.mjs
node --test deploy/*.test.mjs
COMPOSE_DISABLE_ENV_FILE=1 DB_PASSWORD=x MINIO_ROOT_USER=x MINIO_ROOT_PASSWORD=x JWT_SECRET=x \
  docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.admin.yml config --quiet
```

ตรวจสัญญากับ tenants platform (ต้องมี Docker daemon build backend แล้วลบทุกอย่างทิ้งเอง): `node deploy/contract-check.mjs`

รัน backend เองโดยไม่ใช้ Docker Compose: `README.md` ที่ root หัวข้อ "Local Development"

## ข้อจำกัดที่ควรรู้

- **backend รันได้ instance เดียว**: มัน migrate ฐานข้อมูลเองตอน start
- **มี downtime สั้น ๆ ตอน deploy** ระหว่างที่ container ถูกสร้างใหม่ (dump ก่อน deploy ใช้เวลาตามขนาดฐานข้อมูล) ไม่มี rolling update
- `/api/health` ตอบ 200 ตราบที่ process ทำงาน ยังไม่มี endpoint ที่บอกว่าฐานข้อมูลพร้อม (ต่างจาก POS ที่มี `/health/ready`)
- ไม่มีการแจ้งเตือนในตัว (backup ล่าช้า, ดิสก์เต็ม, container unhealthy) ต้องเพิ่มในระบบเฝ้าระวังของ server
- `JWT_SECRET` ที่ใช้ไม่ได้ (สั้นกว่า 32 byte หรือเป็นค่าที่รู้กันทั่วไป) ยังทำให้ backend start ด้วย key สุ่มและ log `crit:` stack ปฏิเสธเฉพาะค่าที่ไม่มีหรือว่าง
- `appsettings.Development.json` และ `appsettings.Production.json` ยังมีข้อความเชื่อมต่อฐานข้อมูลที่มีรหัสผ่านตัวอย่าง stack แทนที่ทั้งคู่ อย่ารัน backend แบบ Development กับฐานข้อมูลที่ไม่ใช่ของตัวเอง
- backend ยังไม่มีการตั้งค่าว่าจะเชื่อ `X-Forwarded-For` จาก network ใด (ใช้ค่าเริ่มต้นของ ASP.NET ที่เชื่อเฉพาะ loopback) `STACK_SUBNET` จึงยังไม่ถูกใช้เพื่อการนี้

### สิ่งที่ซ้อมแล้ว และสิ่งที่ยังไม่ได้ซ้อม

**การย้ายไปที่ `deploy/` ครั้งนี้** ทดสอบในเครื่องนักพัฒนาเท่านั้น โดยไม่มี Docker daemon:
`node --test deploy/*.test.mjs` (Portainer ปลอม, `docker compose config` ของไฟล์จริง), `docker compose config` ก่อนและหลังเทียบกันแล้ว
ต่างกันเฉพาะ subnet ของ `senic-network` และข้อความใน log ของ `backup-offsite` ที่ชี้มาที่เอกสารนี้
**ยังไม่ได้ทำ**: ขั้นตอนใน "ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)" กับ Portainer จริง (การลบและสร้าง stack ด้วยชื่อเดิม, การแก้ compose path, การสร้าง network ใหม่),
workflow ใหม่ทั้งสามบน GitHub, การ build image ด้วย buildx และ cache, การเรียก API ของ Portainer จริง, image `nginx:1.31-alpine` ที่ตรึงไว้ (เป็น image เดียวกับ `nginx:alpine` ณ วันที่ตรึง)

**จาก operations release (รุ่นก่อนหน้า)** ซ้อมบน Docker Desktop ด้วย image ที่ build จากสิ่งที่ git commit ชื่อ project ส่วนตัว และค่าสุ่มที่ทิ้งได้:

- image ทั้งสาม build ได้โดยไม่มีไฟล์ที่ไม่ได้ track
- stack ทั้งหมด start และ healthy ด้วยรหัสผ่านฐานข้อมูลที่มี `;`, `=`, เครื่องหมายคำพูด, ช่องว่าง, `#`, `%` และวงเล็บปีกกา `/health` และ `/api/health` ส่ง build ใน `X-App-Version`
- จาก host: เว็บสองพอร์ตตอบทุกที่อยู่ พอร์ต backend ตอบที่ `127.0.0.1` และถูกปฏิเสธที่ที่อยู่ของเครื่อง ฐานข้อมูล storage และพอร์ต integration ถูกปฏิเสธทั้งสองที่ ไฟล์ admin เปิดสามพอร์ตที่ `127.0.0.1` เท่านั้น
- storage: ทุก bucket เป็น private หลัง job ตั้งค่า กฎที่ตั้งไว้ก่อน (download, public, กฎของโฟลเดอร์, กฎที่เขียนเองของไฟล์เดียว) ถูกลบ คำขอที่ไม่มี credential ได้ 403
- proxy ของเว็บทั้งสองตอบ 502 ขณะ backend หยุด และกลับมา 200 ภายในประมาณสี่วินาทีเมื่อ backend กลับมาด้วยที่อยู่ใหม่ โดยไม่ต้อง restart `/internal` ทุกรูปแบบตัวพิมพ์ได้ 404
- deploy ด้วย `DB_PASSWORD` ที่ฐานข้อมูลไม่มี: dump fail, deploy fail, backend หยุด และ deploy ใหม่ด้วยค่าที่ถูกแล้วกลับมาได้
- เปลี่ยนรหัสในฐานข้อมูลก่อนแล้วจึงเปลี่ยนตัวแปร: healthy (ทำด้วย `ALTER ROLE` ไม่ได้พิมพ์ `\password` จริง) เปลี่ยนตัวแปร storage และ `JWT_SECRET` ใน redeploy เดียว: healthy ไฟล์ยังอยู่
- dump: ก่อน deploy ทุกครั้งพร้อมชื่อ tag, เก็บ 5 ไฟล์ล่าสุด, ลบ dump ตามเวลาที่เก่ากว่า 14 วัน, คำสั่ง dump เอง
- คัดลอกนอก server ไปที่ MinIO อีกเครื่อง: dump, App_Data และ bucket ทั้งสองไปถึง
- volume หายทั้งหมด, stack ใหม่ที่ว่าง, แล้วกู้จากสำเนานอก server: ฐานข้อมูล ไฟล์แนบ และ App_Data กลับมาครบ healthy storage เป็น private
- คำสั่งกู้คืนและย้อนกลับตามที่พิมพ์ไว้ กับฐานข้อมูลทิ้งได้: `FILE` ไม่ได้ตั้ง ว่าง ชี้ไฟล์ที่ไม่มีหรือไม่ใช่ dump และมี session ต่ออยู่ คำสั่งปฏิเสธและฐานข้อมูลไม่ถูกแตะ dump ที่ขาดกลางทางล้มเหลวกลางทาง ข้อความบอกชื่อสำเนา การกู้ครั้งที่สองถูกปฏิเสธ และคำสั่งย้อนกลับคืนข้อมูลครบ
- redeploy ด้วย `IMAGE_TAG` อื่นสร้าง container ใหม่ทั้งสามพร้อม dump ก่อน

ยังไม่ได้ซ้อม: ทุกอย่างบน server จริง, ใน Portainer จริง, ผ่าน reverse proxy จริง, การตรวจพอร์ตจากเครื่องที่สอง, image backend รุ่นก่อน operations release กับไฟล์ stack นี้,
ผู้ให้บริการ S3 จริงและการลบ dump เก่าที่ปลายทาง, การ reboot server หรือ restart Docker, ฐานข้อมูลและ bucket ขนาดใหญ่ (ยังไม่รู้ระยะเวลา)
และ Portainer ใช้เวลาตอบ redeploy นานเท่าใด หรือทำต่อหรือไม่เมื่อ connection ขาดก่อน

### เรื่องที่เจ้าของระบบยังต้องตัดสินใจ

- stack และ volume ใดที่ใช้งานจริง stack เป็นแบบ Git หรือเอดิเตอร์ และ deploy ครั้งล่าสุดของ CI ไปถึงหรือไม่ (หัวข้อย้าย ขั้น 1–2)
- เคยเปิดพอร์ตฐานข้อมูล storage หรือ backend ออกภายนอกหรือไม่ และถ้า storage เคยเปิด ต้องทำอะไรต่อ
- ที่เก็บนอก server ระยะเวลาเก็บ (ข้อกำหนดเก็บเอกสารบัญชีกับข้อมูลส่วนบุคคลใน dump) ข้อมูลหายได้มากที่สุดเท่าใด และกู้ต้องเร็วแค่ไหน จนกว่าจะตั้งปลายทาง ไฟล์แนบไม่มีสำเนา
- จะใช้ deploy แบบ API (ตรึง `IMAGE_TAG`) หรือ webhook และจะเก็บ Required reviewers ไว้หรือไม่
- เอกสารสี่ไฟล์ใน `docs/Example document/` อาจเป็นเอกสารจริงของลูกค้า (ไม่ได้เปิด ย้าย หรือแก้) ต้องให้ผู้มีสิทธิ์ดูข้อมูลลูกค้าตรวจ
- การเขียนประวัติ git ใหม่และการลบ image เก่า ทั้งสองย้อนไม่ได้ ทำหลังจากเปลี่ยนค่าลับทั้งหมดแล้วเท่านั้น

### ไฟล์ใน repository

- `stack.env`, โฟลเดอร์ประวัติของ editor (`.history/`) และ build output (`bin/`, `obj/`) ไม่ถูก track `.gitignore` ครอบคลุมทุกโฟลเดอร์ (รวม `deploy/stack.env`) และสำเนาชื่ออื่น
  (`stack.env.local`, `prod.env`, ...) image build โดยไม่มีไฟล์เหล่านี้ (`backend/.dockerignore` และ `.dockerignore` ของเว็บทั้งสอง)
  และ CI fail ถ้ามีไฟล์แบบนี้ถูก track (`node deploy/check-tracked-files.mjs`) ซึ่งตรวจหลัง push ใน repo สาธารณะไฟล์ที่ push แล้วก็เผยแพร่แล้ว จึงห้ามเก็บไฟล์ที่มีค่าจริงไว้ในโฟลเดอร์ของ repo เลย
- `appsettings*.json` ของ backend ไม่มีคู่ key การแจ้งเตือนแล้ว การตรวจเดียวกัน fail ถ้ามีไฟล์ใดมีค่าของ key, secret หรือ password (พิมพ์ชื่อไฟล์และชื่อ key ไม่พิมพ์ค่า)
- **clone เก่าที่ยังไม่เคย pull ตั้งแต่ operations release** (รวม clone บน server): คัดลอก `stack.env` ในเครื่องไปไว้**นอกโฟลเดอร์ของ repo** ก่อน pull
  ถ้า pull หยุดด้วย "Your local changes to the following files would be overwritten by merge" เพราะ build output หรือ `stack.env` ที่แก้ไว้ (หลังคัดลอกแล้ว) ให้ทิ้งเฉพาะไฟล์เหล่านั้น:

  ```bash
  git restore -- 'backend/src/*/bin/*' 'backend/src/*/obj/*' stack.env
  ```

  (`git status --short` แสดงว่ายังมีอะไรเปลี่ยนอีก) **ห้ามใช้ `git reset --hard` หรือ `git checkout .`** เพราะจะทิ้งงานอื่นที่ยังไม่ได้ commit ด้วย
- **ประวัติ git ไม่ได้ถูกเขียนใหม่** ค่าที่เคยอยู่ในไฟล์เหล่านั้นยังอยู่ในประวัติ, clone, fork และ layer ของ image ที่ publish ก่อนหน้า สิ่งที่ทำให้ค่าเหล่านั้นใช้ไม่ได้คือ "เปลี่ยนรหัสผ่านและกุญแจ"
- รายละเอียดเดิมของ operations release (ภาษาอังกฤษ) ยังอ่านได้จากประวัติ: `git show cd9688d:docs/operations-release-notes.md`
