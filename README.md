# Senic Billing Next 🚀

**ระบบจัดการเอกสารการเงินและบิลลิ่งออนไลน์ (SaaS)** ที่ออกแบบมาเพื่อยกระดับการทำบัญชีและออกเอกสารสำหรับธุรกิจ SME และธุรกิจค้าปลีกของไทย รองรับการพิมพ์ใบเสนอราคา, ใบกำกับภาษี, ใบเสร็จรับเงิน, บิลเงินสด และใบส่งของ

ตัวระบบถูกสร้างด้วยสถาปัตยกรรมระดับ Enterprise (**Clean Architecture** และ **Multi-tenant**) รองรับความปลอดภัยสูง และมาพร้อมกับ UI ที่หรูหรา ใช้งานง่าย (Glassmorphism & Dual Theme) ตอบโจทย์ทั้งการใช้งานผ่านคอมพิวเตอร์และโทรศัพท์มือถือ

---

## 🌟 ฟีเจอร์หลัก (Key Features)

### 📦 ระบบจัดการคลังสินค้าและบาร์โค้ด (Inventory & Barcode POS-ready)
- **Automated Stock Deduction**: ระบบตัดสต็อกสินค้าอัตโนมัติเมื่อมีการออกเอกสาร บิลเงินสด, ใบส่งของ หรือ ใบกำกับภาษี
- **Barcode Scanner Integration**: รองรับการใช้งานร่วมกับเครื่องสแกนบาร์โค้ด (Barcode Scanner) ในหน้าออกบิล สแกนปุ๊บ สินค้าเด้งเข้าบิลปั๊บ พร้อมบวกจำนวน (Quantity) ให้อัตโนมัติหากสแกนสินค้าเดิมซ้ำ
- **SKU & Barcode Separation**: รองรับการจัดเก็บทั้งรหัสสินค้า (SKU) ภายใน และรหัสบาร์โค้ดสากลแยกกันอย่างชัดเจน

### 🤖 AI Integration & Advanced Workflow
- **Multi AI Agents System**: สถาปัตยกรรมที่รองรับการทำงานของ AI หลายตัวร่วมกัน เพื่อช่วยประมวลผลข้อมูล วิเคราะห์ และให้คำแนะนำแบบเจาะลึก
- **Senic AI Assistant**: ระบบแชทบอทอัจฉริยะแบบลอยตัว (Floating Chat) ที่ช่วยตอบคำถามและให้คำแนะนำผู้ใช้งาน พร้อม Integrated Database Search
- **Recurring Invoices**: ระบบตั้งเวลาสร้างเอกสารซ้ำอัตโนมัติ (Background Service) พร้อม Cron Job Scheduling (รองรับรายวัน, สัปดาห์, เดือน, ปี)
- **Public Shared Links**: สามารถสร้างลิงก์สำหรับแชร์เอกสาร (Invoices, Quotations) ให้ลูกค้าเปิดดูผ่านเว็บได้ทันทีโดยไม่ต้องล็อกอิน
- **Payment Gateway (Omise)**: ลูกค้าชำระผ่าน PromptPay QR บนหน้าเอกสาร และอัปเดตสถานะบิลอัตโนมัติ (ปิดการสร้าง Payment Link แล้ว)

### 👥 Customer & Document Management
- **Customer Branch Management**: รองรับระบบสาขาของลูกค้า (เช่น สำนักงานใหญ่ หรือ สาขาย่อย) เพื่อการออกใบกำกับภาษีที่ถูกต้องตามหลักสรรพากร
- **Document Attachments**: สามารถอัปโหลดไฟล์แนบ (สลิปโอนเงิน, เอกสารอ้างอิง) ผูกติดกับเอกสารแต่ละใบได้
- **Smart Forms**: ฟอร์มออกเอกสารที่รองรับการคำนวณภาษีมูลค่าเพิ่ม (VAT 7%) ทั้งแบบ **รวมภาษี (Inclusive)** และ **แยกภาษี (Exclusive)**

### 🏢 SaaS Multi-Tenant & Super Admin Portal
- **Super Admin Portal**: ระบบ Web Portal สำหรับผู้ให้บริการ (Platform Provider) แบบแยกขาดจากหน้าบ้าน SME เพื่อบริหารจัดการระบบในภาพรวม
- **Subscription Plans**: สร้างและปรับแต่งแพ็กเกจราคา (เช่น Free, Basic, Pro, Enterprise) พร้อมตั้งค่าราคาแบบรายเดือนและรายปี
- **Usage & Quota Limits**: จัดการขีดจำกัดของผู้ใช้บริการ เช่น จำนวน User สูงสุดต่อองค์กร หรือโควต้าเอกสารสูงสุดต่อเดือน
- **Tenant Management**: ดูรายชื่อลูกค้าแบบรวมศูนย์ พร้อมปุ่มระงับการเข้าถึงระบบ (Suspend/Activate) ได้ทันทีจากฝั่ง Admin
- **SME Settings**: หน้าต่างจัดการ Profile องค์กรสำหรับลูกค้า นำโลโก้/ข้อมูลบริษัทไปแสดงผลลงใบแจ้งหนี้อัตโนมัติ

### 🚀 Premium SaaS & Enterprise Features
- **SaaS Payment Integration**: ชำระค่าแพ็กเกจ SaaS ผ่าน PromptPay (**Omise Payment Gateway**) หรือโอนเงิน (ปิดการชำระด้วยบัตรไว้ก่อน)
- **Tax Reports & Excel Export**: ประมวลผลและส่งออกรายงานภาษีขายประจำเดือนในรูปแบบไฟล์ **Excel (.xlsx)** ด้วย `ClosedXML`
- **LINE Integration**: ลูกค้า (Tenant) สามารถบันทึก LINE Notify Token เพื่อรับการแจ้งเตือนต่างๆ และสามารถ **แชร์ลิงก์เอกสารให้ลูกค้าผ่าน LINE ได้ทันที** ด้วยปุ่ม "Share to LINE"
- **Role-based Access Control (RBAC)**: ระบบจัดการพนักงานภายในองค์กรแบบเจาะจงสิทธิ์ (Admin, Accountant, Sales, User) พร้อมระบบจัดการ Token ภายใน JWT
- **e-Tax XML Preparation**: สร้างไฟล์ **e-Tax Invoice XML** ตามมาตรฐาน UN/CEFACT สำหรับนำไปเซ็นดิจิทัลและส่งกรมสรรพากรได้อย่างสมบูรณ์

### 🎨 Frontend & User Experience (React 19 + Tailwind CSS v4)
- **Multi-language (i18n)**: รองรับการสลับภาษา ไทย/อังกฤษ ได้ทันทีแบบไม่ต้องรีเฟรชหน้า 
- **Dual Theme System**: รองรับการเปลี่ยนธีม "Warm Horizon" (สีส้มอบอุ่น) และ "Deep Ocean" (สีน้ำเงินเข้ม) สลับได้ทันทีแบบ Real-time
- **Balanced Layout Architecture**:
  - **Desktop**: Sidebar เลื่อนและหด (Collapse) ได้อย่างลื่นไหล
  - **Mobile**: ใช้ **BottomNav** และ **Floating Action Button (FAB)** สำหรับเรียกออกเอกสารด่วน
  - **Responsive Tables**: แปลงตารางข้อมูลให้เป็น Card List ที่อ่านง่ายเมื่ออยู่บนหน้าจอมือถือ
- **Real-time Notifications (SignalR)**: ระบบแจ้งเตือนแบบเรียลไทม์ผ่าน WebSocket
- **A4 Document Print Templates**: ระบบจำลองการพิมพ์เอกสารมาตรฐาน A4 (Print View) แสดงผลตรงปก (CSS `@media print`)

### 🛡️ Security, Auditing & Architecture (.NET 10 + PostgreSQL)
- **Role-based Access Control (RBAC)**: ระบบจัดการผู้ใช้งานและกำหนดสิทธิ์แบบละเอียดยิบ (Granular Permissions)
- **Document History & Audit Logs**: ระบบบันทึกประวัติการแก้ไขเอกสาร (Audit Trail) ติดตามการเปลี่ยนแปลงระดับ Field
- **Clean Architecture**: โครงสร้างโค้ดที่แยกส่วนประกอบชัดเจน (Domain, Application, Infrastructure, API)
- **Row-level Multi-Tenancy**: รองรับลูกค้าหลายองค์กรในฐานข้อมูลเดียว ป้องกันข้อมูลรั่วไหลข้าม Tenant ด้วย EF Core Global Query Filters
- **High Concurrency Control**: การสร้างเลขเอกสารแบบเรียงลำดับรองรับผู้ใช้งานจำนวนมากพร้อมกันโดยไม่ซ้ำซ้อน ด้วยกลไก Optimistic Concurrency
- **Precision Currency Math**: จัดเก็บข้อมูลทางการเงินด้วย `decimal(18,4)` รองรับเศษสตางค์อย่างแม่นยำ

---

## 💻 เทคโนโลยีที่ใช้ (Tech Stack)

### Frontend (Client-side)
* **Framework:** React 19, TypeScript, Vite
* **Internationalization:** i18next, react-i18next
* **Styling:** Tailwind CSS v4
* **State Management & Routing:** Zustand, React Router v7
* **Real-time:** @microsoft/signalr
* **Icons:** Lucide React

### Backend (Server-side)
* **Framework:** .NET 10 (ASP.NET Core Web API)
* **ORM:** Entity Framework Core 10 (Npgsql)
* **Database:** PostgreSQL 16
* **Background Jobs:** .NET Hosted Services (IHostedService)
* **Security:** JWT Bearer Authentication
* **Integrations:** Omise (Payment), MailKit (SMTP Email)

### DevOps & Deployment
* **Containerization:** Docker (Multi-stage builds)
* **CI/CD:** GitHub Actions
* **Container Management:** Portainer (via Webhooks)

---

## 📁 โครงสร้างโปรเจกต์ (Project Structure)

```text
senic-billing-next/
├── backend/                              # .NET 10 Solution
│   ├── src/SenicBilling.Domain/          # แกนกลางธุรกิจ (Entities, Enums, Interfaces)
│   ├── src/SenicBilling.Application/     # ลอจิกการทำงาน (Services, DTOs)
│   ├── src/SenicBilling.Infrastructure/  # EF Core DbContext, Data Access, Background Jobs
│   ├── src/SenicBilling.API/             # Controllers, SignalR Hubs, Middlewares, DI
│   └── Dockerfile                        # .NET Multi-stage build
├── frontend/                             # React 19 SPA (SME Tenant Portal)
│   ├── src/                              # Components, Hooks, Pages, Services
│   ├── public/                           # Static assets & Web App Manifest
│   ├── nginx.conf                        # Reverse proxy rules
│   └── Dockerfile                        # Node + Nginx Multi-stage build
├── admin-frontend/                       # React 19 SPA (Super Admin Portal)
│   ├── src/                              # Components, Hooks, Pages, Services
│   ├── nginx.conf                        # Reverse proxy rules
│   └── Dockerfile                        # Node + Nginx Multi-stage build
├── .github/workflows/
│   ├── ci.yml                            # ตรวจทุก pull request (และถูกเรียกจาก deploy.yml)
│   ├── deploy.yml                        # merge เข้า main: ตรวจ → build images → deploy ผ่าน Portainer
│   └── portainer-stack.yml               # สร้าง stack ใน Portainer ครั้งแรก (กดเอง)
└── deploy/                               # ทุกอย่างของการ deploy อยู่ที่นี่ คู่มือ: deploy/README.md
    ├── docker-compose.yml                # Portainer Git stack (Services, Database, MinIO, Backups)
    ├── docker-compose.admin.yml          # (ทางเลือก) เปิดพอร์ต Database/MinIO เฉพาะ 127.0.0.1
    ├── stack.env.example                 # รายชื่อตัวแปรของ stack พร้อมค่าตัวอย่าง (ไม่มีค่าลับ)
    ├── portainer.mjs                     # create / preflight / deploy / wait-healthy ที่ CI เรียก
    └── *.test.mjs, check-*.mjs           # การตรวจไฟล์ deploy: node --test deploy/*.test.mjs
```

---

## 🛠️ วิธีการติดตั้งและรันระบบ (Local Development)

### ข้อกำหนดเบื้องต้น (Prerequisites)
1. **Node.js** v22+
2. **.NET 10 SDK**
3. **PostgreSQL** v16+ (หรือรันผ่าน Docker)
4. **MinIO** (หรือ S3-compatible storage อื่น) สำหรับไฟล์แนบและโลโก้ (รันผ่าน Docker ได้)

### 0. ฐานข้อมูลและที่เก็บไฟล์สำหรับเครื่องนักพัฒนา

Backend ไม่มีรหัสผ่านฐานข้อมูลหรือ Storage credentials ฝังอยู่ในโค้ดอีกต่อไป และ `deploy/docker-compose.yml`
เป็น Stack สำหรับ Production (ไม่เปิดพอร์ตของ PostgreSQL / MinIO ออกมา) ดังนั้นสำหรับการพัฒนาให้รัน
สองบริการนี้เอง โดย **ตั้งค่าของคุณเอง** (อย่าใช้ค่าจริงของ Production) แล้วส่งให้ Backend ผ่าน
Environment Variables:

```bash
# ตั้งค่าของคุณเองในเทอร์มินัลนี้ (ตัวอย่างสำหรับ bash; PowerShell ใช้ $env:NAME = '...')
export DEV_DB_PASSWORD='<รหัสผ่านที่คุณตั้งเอง>'
export DEV_STORAGE_USER='<ชื่อผู้ใช้ อย่างน้อย 3 ตัวอักษร>'
export DEV_STORAGE_PASSWORD='<รหัสผ่าน อย่างน้อย 8 ตัวอักษร>'

# PostgreSQL และ MinIO เปิดพอร์ตเฉพาะ 127.0.0.1 ของเครื่องนี้
docker run -d --name billing-dev-db -p 127.0.0.1:5432:5432 \
  -e POSTGRES_PASSWORD="$DEV_DB_PASSWORD" -e POSTGRES_DB=senic_billing postgres:16-alpine
docker run -d --name billing-dev-minio -p 127.0.0.1:9000:9000 \
  -e MINIO_ROOT_USER="$DEV_STORAGE_USER" -e MINIO_ROOT_PASSWORD="$DEV_STORAGE_PASSWORD" \
  pgsty/minio:RELEASE.2026-08-04T00-00-00Z server /data

# ค่าที่ Backend อ่าน (ต้องตั้งในเทอร์มินัลเดียวกับที่รัน dotnet)
export ConnectionStrings__DefaultConnection="Host=localhost;Port=5432;Database=senic_billing;Username=postgres;Password=$DEV_DB_PASSWORD"
export Minio__Endpoint=localhost:9000
export Minio__AccessKey="$DEV_STORAGE_USER"
export Minio__SecretKey="$DEV_STORAGE_PASSWORD"
```

- หากไม่ตั้ง `Minio__AccessKey` และ `Minio__SecretKey` Backend ยังเริ่มทำงานได้ แต่จะมี Warning หนึ่งบรรทัด
  และการอัปโหลดไฟล์แนบ/โลโก้จะใช้งานไม่ได้ (`/health` ยังตอบ 200 จึงให้ดู Warning ใน Log)
- แทน `ConnectionStrings__DefaultConnection` จะตั้งแยกส่วนเป็น `Database__Host`, `Database__Port`,
  `Database__Name`, `Database__Username`, `Database__Password` ก็ได้ (รหัสผ่านมีอักขระพิเศษได้)
- โปรเจกต์นี้ไม่ได้ใช้ `dotnet user-secrets` ให้ใช้ Environment Variables ตามด้านบน
- ไฟล์ `deploy/stack.env.example` ไม่ถูกอ่านโดย `dotnet run` หากต้องการลองทั้ง Stack ด้วย Docker Compose
  ให้คัดลอกไปไว้ **นอกโฟลเดอร์ Repository** แล้วใช้ `docker compose --env-file <ไฟล์นั้น>`
  (ต้องการ Docker network `senic-internal` และ Images จาก GHCR; ดู `deploy/README.md` หัวข้อ "ทดสอบ stack ในเครื่อง")

### 1. การรันฝั่ง Backend
```bash
# เข้าสู่โฟลเดอร์ backend (เทอร์มินัลเดียวกับที่ตั้ง Environment Variables ในข้อ 0)
cd backend

# อัปเดตโครงสร้างฐานข้อมูล (EF Core Migrations)
dotnet ef database update --project src/SenicBilling.Infrastructure --startup-project src/SenicBilling.API

# รัน API Server (ค่าเริ่มต้น http://localhost:5220 หรือตามที่ตั้งค่าไว้ใน launchSettings.json)
cd src/SenicBilling.API
dotnet run
```

### 2. การรันฝั่ง Frontend (SME Portal)
```bash
# เข้าสู่โฟลเดอร์ frontend
cd frontend

# ติดตั้ง Dependencies
npm install

# รัน Development Server (Vite)
npm run dev
```

### 3. การรันฝั่ง Admin Frontend (Super Admin Portal)
```bash
# เข้าสู่โฟลเดอร์ admin-frontend
cd admin-frontend

# ติดตั้ง Dependencies
npm install

# รัน Development Server (Vite)
npm run dev
```

---

## 🚀 การ Deploy ด้วย CI/CD & Portainer

**คู่มือฉบับเต็มสำหรับผู้ดูแลระบบอยู่ที่ [`deploy/README.md`](deploy/README.md)** (ภาษาไทย ทุกขั้นตอน
พร้อมวิธีตรวจและวิธีย้อนกลับ) ถ้า stack ใน Portainer ยังชี้ไปที่ `docker-compose.yml` ที่ราก repository ให้ทำหัวข้อ
"ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)" ก่อน merge ครั้งแรก

ลำดับเมื่อมีการ merge เข้า `main`:

1. **`ci.yml`** ทำงานกับทุก pull request: backend, frontend, admin-frontend (รวม Playwright E2E), contract,
   ไฟล์ deploy (`node --test deploy/*.test.mjs`, `docker compose config`) และกติกาของ migration
2. **`deploy.yml`** ทำงานเมื่อ push เข้า `main` (หรือกด Run workflow): เรียก `ci.yml` อีกครั้ง →
   build images ทั้ง 3 ตัวขึ้น **GHCR** ด้วย tag `sha-<12 ตัวแรกของ commit>` และ `latest`
3. job **Deploy with Portainer** (environment `production`) สั่ง Portainer ดึง Git และ redeploy stack ด้วย
   `IMAGE_TAG` ใหม่ แล้วรอจนที่อยู่ `HEALTH_URL` ตอบเวอร์ชันใหม่ (header `X-App-Version`) จึงถือว่า deploy สำเร็จ
4. ถ้ายังไม่ได้ตั้งค่าการเชื่อม Portainer จะได้ job **Nothing was deployed** แทน (images ถูก build แล้ว แต่ไม่มีอะไรถูก deploy)

> **ค่าที่ใช้จริงบน Production อยู่ใน Environment Variables ของ Stack ใน Portainer เท่านั้น** ไฟล์ `deploy/stack.env.example` เป็นเพียงรายชื่อตัวแปรพร้อมค่าตัวอย่าง ไม่มีอะไรอ่านไฟล์ `stack.env` ตอน Deploy และห้ามนำไฟล์ `stack.env` เข้า git (CI จะไม่ผ่าน) ค่าที่ GitHub ต้องมี (secrets และ variables ของ environment `production`) อยู่ใน `deploy/README.md` หัวข้อ "ขั้นที่ 4: ตั้งค่าการ deploy อัตโนมัติ"
