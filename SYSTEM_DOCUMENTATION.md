# 📚 เอกสารการพัฒนาระบบ Senic Billing Next (System Documentation)

## 1. 🌟 ภาพรวมของระบบ (System Overview)
**Senic Billing Next** เป็นแพลตฟอร์มการจัดการเอกสารทางการเงินและระบบบิลลิ่ง (SaaS Billing Platform) ที่ถูกออกแบบมาเพื่อรองรับการใช้งานของธุรกิจ SME และองค์กรขนาดเล็ก-กลาง (B2B SaaS) ระบบมีความสามารถตั้งแต่การออกเอกสาร (ใบเสนอราคา, ใบกำกับภาษี, ใบเสร็จรับเงิน, บิลเงินสด, ใบส่งของ) ไปจนถึงการบริหารจัดการสต็อกสินค้า (Inventory) และฐานข้อมูลลูกค้า (CRM)

จุดเด่นของแพลตฟอร์มคือถูกพัฒนาด้วย **Clean Architecture** และ **Multi-Tenant Architecture** (Row-level Isolation) ซึ่งช่วยให้ผู้ให้บริการระบบ (Platform Provider) สามารถให้บริการลูกค้าหลายบริษัท (Tenants) ภายในฐานข้อมูลเดียวกันได้อย่างปลอดภัยและแยกข้อมูลออกจากกันอย่างเด็ดขาด นอกจากนี้ยังรองรับการจ่ายเงินรายเดือน (Subscription) ผ่าน **Omise Payment Gateway**

---

## 2. 📁 โครงสร้างโปรเจกต์ (Project Structure)
ระบบถูกแบ่งออกเป็น 3 ส่วนหลัก (Monorepo-style structure):

```text
senic-billing-next/
├── backend/                              # .NET 10 Backend API (Clean Architecture)
│   ├── src/SenicBilling.Domain/          # Core: Entities, Enums, Interfaces, Exceptions
│   ├── src/SenicBilling.Application/     # Logic: Use Cases, DTOs, Services, Interfaces
│   ├── src/SenicBilling.Infrastructure/  # External: EF Core DbContext, Omise Integration, MailKit, MinIO
│   ├── src/SenicBilling.API/             # Presentation: Controllers, JWT Auth, SignalR Hubs
│   └── Dockerfile                        # Multi-stage Docker build สำหรับ Backend
│
├── frontend/                             # React 19 SPA (SME Tenant Portal)
│   ├── src/
│   │   ├── components/                   # UI Components (auth, dashboard, documents, settings)
│   │   ├── pages/                        # Page Routes
│   │   ├── store/                        # Zustand stores (Auth, Locale, Theme)
│   │   └── services/                     # Axios API Clients
│   ├── nginx.conf                        # Reverse Proxy configuration
│   └── Dockerfile                        # Multi-stage Docker build สำหรับ Frontend
│
├── admin-frontend/                       # React 19 SPA (Super Admin / Provider Portal)
│   ├── src/
│   │   ├── components/                   # Admin UI Components (tenants, plans, usage)
│   │   ├── pages/                        # Admin Routes
│   │   └── services/                     # Admin API Clients
│   └── Dockerfile                        # Multi-stage Docker build สำหรับ Admin Frontend
│
├── .github/workflows/ci-cd.yml           # GitHub Actions (CI/CD Pipeline)
├── docker-compose.yml                    # Portainer Deployment Stack (Services, Database, MinIO)
├── stack.env.example                     # แม่แบบ Environment Variables (ไม่มีค่าลับ)
└── stack.env                             # Environment Variables จริง (มีค่าลับ — ต้องไม่อยู่ใน git; ถ้า `git ls-files stack.env` ยังแสดงไฟล์นี้ ให้เจ้าของ repo ถอดออกจาก index และเปลี่ยนค่าลับทั้งหมด)
```

---

## 3. 💻 เทคโนโลยีที่ใช้ (Tech Stack)

### 🚀 Backend
- **Framework:** .NET 10 (ASP.NET Core Web API)
- **Architecture:** Clean Architecture, Dependency Injection
- **ORM:** Entity Framework Core 10 (Npgsql)
- **Database:** PostgreSQL 16 (Relational Database รองรับ JSONB)
- **Object Storage:** MinIO (S3-compatible) สำหรับเก็บไฟล์และเอกสารแนบ
- **Authentication:** JWT Bearer (JSON Web Token) + Role-based Access Control (RBAC)
- **Real-time Communication:** Microsoft SignalR (WebSockets)
- **Third-party Integrations:** 
  - Omise.Net (Payment Gateway)
  - MailKit (SMTP Email)
  - ClosedXML (Excel Reports Export)

### 🎨 Frontend (Tenant & Admin Portal)
- **Framework:** React 19 (TypeScript) + Vite
- **Styling:** Tailwind CSS v4 (Glassmorphism & CSS Variables for Themes)
- **State Management:** Zustand
- **Routing:** React Router v7
- **Internationalization:** i18next & react-i18next (Multi-language Support)
- **Icons:** Lucide React
- **Notifications:** Web Push API (VAPID)

### ⚙️ DevOps & Deployment
- **Containerization:** Docker & Docker Compose
- **Orchestration:** Portainer (Webhook Deployments)
- **CI/CD:** GitHub Actions (Build and push to GitHub Container Registry `ghcr.io`)

---

## 4. 🎯 ฟีเจอร์หลัก (Key Features)

### 🏢 4.1 SaaS & Multi-Tenancy
- **Tenant Management:** สมัครสมาชิกบริษัทใหม่ (Onboarding) ข้อมูลทุกอย่างจะถูกผูกกับ `TenantId` และป้องกันการมองเห็นข้ามบริษัทด้วย EF Core Global Query Filter
- **Subscription Plans:** ระบบแพ็กเกจค่าบริการรายเดือน (Free, Basic, Pro, Enterprise) ผูกกับ Omise API (Create Customer & Card Charge)
- **Super Admin Dashboard:** แดชบอร์ดเฉพาะสำหรับผู้ให้บริการ เพื่อดูภาพรวมลูกค้า, สถิติรายได้, โควต้าการใช้งาน และระงับการใช้งานลูกค้า (Suspend)

### 📄 4.2 Document Management & Billing
- **Dynamic Documents:** สร้างเอกสาร 5 ประเภท: ใบกำกับภาษี, ใบเสร็จรับเงิน, ใบเสนอราคา, บิลเงินสด, ใบส่งของ
- **Tax Calculation:** รองรับระบบ VAT แบบ Inclusive (รวมภาษี) และ Exclusive (แยกภาษี) รวมถึง ภาษีหัก ณ ที่จ่าย (Withholding Tax)
- **e-Tax XML Generation:** สร้างไฟล์เอกสาร e-Tax แบบ XML ตามมาตรฐาน UN/CEFACT พร้อมส่งกรมสรรพากร
- **Recurring Invoices:** ระบบตั้งเวลาออกบิลซ้ำอัตโนมัติ (Background Worker)

### 🤝 4.3 Collaboration & Integrations
- **Role-based Access Control (RBAC):** กำหนดสิทธิ์พนักงานภายใน Tenant (Admin, Accountant, Sales, User)
- **LINE Integration:** ผูก LINE Notify Token ขององค์กรเพื่อรับการแจ้งเตือนยอดชำระเงิน และมีฟีเจอร์แชร์ลิงก์เอกสารให้ลูกค้าผ่านแอป LINE (Share to LINE)
- **Excel Tax Reports:** ดาวน์โหลดรายงานภาษีขายประจำเดือนเป็นไฟล์ `.xlsx` (ใช้งานร่วมกับฝ่ายบัญชีได้ทันที)

---

## 5. 🔌 API Documentation (อ้างอิง Endpoints หลัก)

ระบบใช้งาน RESTful API พร้อมด้วย `Authorization: Bearer <token>` ทุก Endpoints (ยกเว้น Login/Register)

### 🔑 1. Authentication (`/api/auth`)
- `POST /api/auth/login` - เข้าสู่ระบบและรับ JWT + Refresh Token
- `POST /api/auth/register` - สร้างบัญชีผู้ใช้งานใหม่ภายในองค์กร
- `GET /api/auth/config` - (ไม่ต้องล็อกอิน) บอกหน้า Login ว่าเปิด Demo Login อยู่หรือไม่ (`demoLoginEnabled`)
- `POST /api/auth/demo-login` - ใช้ได้เฉพาะเมื่อ Environment เป็น `Development` **และ** ตั้ง `Auth:DemoLoginEnabled=true` (ค่าเริ่มต้นปิด; นอกเหนือจากนี้ตอบ 404)

### 🏢 2. Tenant & Organization (`/api/tenants`)
- `GET /api/tenants/current` - ดึงข้อมูลโปรไฟล์บริษัทที่กำลังล็อกอิน
- `PUT /api/tenants/profile` - อัปเดตข้อมูลบริษัท (ที่อยู่, ชื่อบริษัท, TaxID, LINE Notify Token, Logo)

### 👥 3. Tenant Users (Staff Management) (`/api/tenant-users`)
- `GET /api/tenant-users` - ดึงรายชื่อพนักงานทั้งหมดในองค์กร
- `POST /api/tenant-users` - เชิญพนักงานใหม่ (สร้าง User ผูกกับ Tenant)
- `PUT /api/tenant-users/{id}/role` - ปรับเปลี่ยนสิทธิ์ (Role: Admin, Sales, Accountant, User)
- `DELETE /api/tenant-users/{id}` - ยกเลิกการเข้าถึงของพนักงาน (Soft Delete)

### 💳 4. SaaS Subscription (`/api/tenant-subscriptions`)
- `GET /api/tenant-subscriptions/current` - ดึงสถานะแพ็กเกจปัจจุบันและวันหมดอายุ
- `POST /api/tenant-subscriptions/checkout` - สร้างรายการชำระเงินตัดบัตรเครดิตผ่าน Omise ด้วย `omiseToken`

### 📄 5. Documents (Tax Invoices example: `/api/tax-invoices`)
- `GET /api/tax-invoices` - ดึงรายการใบกำกับภาษีทั้งหมด (รองรับ Pagination & Search)
- `GET /api/tax-invoices/{id}` - ดึงรายละเอียดใบกำกับภาษี 1 ใบพร้อมรายการสินค้า (Lines)
- `POST /api/tax-invoices` - สร้างร่าง (Draft) ใบกำกับภาษีใหม่
- `PUT /api/tax-invoices/{id}` - อัปเดตรายละเอียดใบกำกับภาษี (เฉพาะสถานะ Draft)
- `DELETE /api/tax-invoices/{id}` - ยกเลิก (Cancel) ใบกำกับภาษี (ต้องระบุเหตุผล)
- `GET /api/tax-invoices/{id}/e-tax-xml` - ส่งออกไฟล์ e-Tax XML มาตรฐาน UN/CEFACT

### 📊 6. Reports (`/api/reports`)
- `GET /api/reports/tax-invoices/excel` - สร้างไฟล์ Excel รายงานภาษีขาย โดยรับ Query Params `month` และ `year`

### 📦 7. Master Data
- `GET, POST, PUT /api/customers` - จัดการฐานข้อมูลลูกค้าเป้าหมาย
- `GET, POST, PUT /api/products` - จัดการฐานข้อมูลสินค้าและบริการ (Inventory & SKU)

### 👑 8. Super Admin Operations (`/api/superadmin/...`)
*(เข้าถึงได้เฉพาะ Policy `PlatformAdmin`: Role SuperAdmin / SystemAdmin หรือ Admin ของ Tenant เจ้าของแพลตฟอร์ม)*
- `GET /api/superadmin/tenants` - ดูรายชื่อบริษัท/ลูกค้าทั้งหมดในแพลตฟอร์ม
- `POST /api/superadmin/tenants` - สร้างองค์กรใหม่พร้อมผู้ดูแลองค์กร
- `POST /api/superadmin/tenants/{id}/suspend` และ `POST /api/superadmin/tenants/{id}/activate` - ระงับการเข้าถึง (Suspend) หรือเปิดใช้งาน Tenant
- `PUT /api/superadmin/tenants/{id}/plan` - กำหนดแพ็กเกจให้ Tenant
- `POST /api/superadmin/tenants/{id}/impersonate` - ออกโทเค็นเข้าดูในฐานะองค์กร (บันทึก Audit Log)
- `GET, POST /api/superadmin/plans`, `PUT /api/superadmin/plans/{id}` - จัดการราคาแพ็กเกจ (Subscription Plans)
- `GET /api/superadmin/billing/stats`, `GET /api/superadmin/billing/invoices` - สถิติรายได้และใบแจ้งหนี้ค่าบริการ
- `POST /api/superadmin/billing/invoices/{id}/mark-paid` - บันทึกรับชำระใบแจ้งหนี้ค่าบริการด้วยมือ
- `GET, POST /api/superadmin/announcements`, `PUT, DELETE /api/superadmin/announcements/{id}` - ประกาศถึงทุก Tenant (ประกาศที่มาจาก senic-tenants-platform แสดงแบบอ่านอย่างเดียว แก้ไข/ลบตอบ 409)

> หมายเหตุ: `/api/admin/users` และ `/api/admin/roles` เป็นการจัดการผู้ใช้/สิทธิ์ **ภายในองค์กรของตนเอง** (Role Admin) ไม่ใช่ของ Super Admin

### 🔗 9. Platform Integration API (`/internal/platform/v1`)
API สำหรับให้ **senic-tenants-platform** (ระบบกลางที่ดูแลลูกค้า แพ็กเกจ และ Subscription ของทุกผลิตภัณฑ์) เรียกเข้ามาจัดการ Tenant ของ Billing
สัญญา (contract) และกฎความปลอดภัยอยู่ใน repo `senic-tenants-platform`: `contracts/product-integration.v1.yaml` และ `docs/integration-security.md`

| Method | Path | หน้าที่ |
|--------|------|---------|
| `GET` | `/capabilities` | product = `billing`, ownerLoginField = `username`, limit keys = `max_users`, `max_documents_per_month`, feature keys = ไม่มี, `supportsLegacyImport: true` |
| `GET` | `/tenants?page=&pageSize=` | รายชื่อ Tenant ทั้งหมด (ไม่รวม Tenant เจ้าของแพลตฟอร์ม) พร้อม `legacy`; `entitlement: null` ถ้ายังไม่เคยได้รับ |
| `GET` | `/tenants/{tenantId}` | ข้อมูล Tenant + `legacy` + entitlement ปัจจุบัน |
| `GET` | `/legacy/plans` | แพ็กเกจเดิมของ Billing ทุกตัว (รวมที่ปิดขายแล้ว) + `no-plan` สำหรับให้ platform import — อ่านอย่างเดียว |
| `PUT` | `/tenants/{tenantId}` | สร้าง Tenant (ต้องมี `owner`) หรือแก้ไขข้อมูลโปรไฟล์; 409 `owner_login_taken` ถ้า username ซ้ำ, 409 `tax_id_taken` ถ้า Tenant อื่นใช้ Tax ID นี้อยู่ |
| `PUT` | `/tenants/{tenantId}/entitlement` | แทนที่ entitlement — เก็บเฉพาะ `version` ที่สูงกว่าเดิม |
| `GET` | `/tenants/{tenantId}/usage` | ผู้ใช้ที่เปิดใช้งาน และจำนวนเอกสารเดือนนี้ (นับแบบเดียวกับการตรวจโควต้า) |
| `POST` | `/tenants/{tenantId}/impersonation` | ออกลิงก์เข้าสู่ระบบอายุสั้น (ค่าเริ่มต้น 60 นาที) ให้ผู้ดูแลแพลตฟอร์ม |
| `GET` | `/announcements` | ประกาศทั้งหมดที่ platform ส่งมา (ไม่รวมประกาศที่ Super Admin ของ Billing สร้างเอง) |
| `PUT` | `/announcements/{announcementId}` | สร้าง/แทนที่ประกาศจาก platform — เก็บเฉพาะ `version` ที่สูงกว่าเดิม (ต่ำกว่าหรือเท่ากันไม่เปลี่ยนอะไร ตอบสิ่งที่เก็บอยู่) |
| `DELETE` | `/announcements/{announcementId}` | ถอนประกาศ ตอบ 204 เสมอ (รวมถึง id ที่ไม่รู้จัก) |

**การเข้าถึง (4 ชั้น):** (1) nginx ของทั้งสอง Frontend ตอบ 404 ให้ `/internal/` (2) Backend ตอบเฉพาะบน Internal Port (ค่าเริ่มต้น 8081 ซึ่งไม่ publish ออก host; บนพอร์ตนี้มีแค่ API นี้กับ `/health`) (3) ที่อยู่ผู้เรียก (TCP peer จริง ไม่ดู `X-Forwarded-For`) ต้องอยู่ใน `AllowedNetworks` (4) Header `X-Platform-Key` ต้องตรงกับ SHA-256 hash ที่ตั้งไว้ — ข้อ 2–3 ตอบ 404, ข้อ 4 ตอบ 401 ถ้าไม่ได้ตั้ง hash ไว้เลย API นี้ปิด (404 ทั้งหมด)
ทุกการเขียนถูกบันทึกลง `AuditLogs` โดยชื่อผู้ใช้เป็น `platform:<X-Platform-Actor>`

**การตั้งค่า (`PlatformIntegration`, ดู `stack.env.example`):**

| Key | ค่าเริ่มต้น | ความหมาย |
|-----|-------------|----------|
| `InternalPort` | `8081` | พอร์ตภายในสำหรับ API นี้ |
| `AllowedNetworks` | ว่าง (ไม่อนุญาตใคร) | CIDR หรือ IP ของ platform backend บน network `senic-internal` |
| `KeyHashes` | ว่าง (API ปิด) | รายการ SHA-256 hex ของ service key (หลายค่าได้เพื่อหมุนเวียนคีย์) |
| `EnforceEntitlements` | `false` | `false` = บังคับใช้จากฟิลด์เดิม (`Tenant.IsActive`, `SubscriptionStatus`, `CurrentPlan`) เหมือนที่ผ่านมา; `true` = บังคับใช้จาก entitlement ที่ platform ส่งมา (ไม่มี entitlement / สถานะ Suspended, Cancelled, Expired / เลย `blockAfter` = ใช้งานไม่ได้) |

การตัดสินว่า Tenant "ใช้งานได้หรือไม่ และมีโควต้าเท่าไร" อยู่ที่เดียวคือ `IEntitlementService` (`SenicBilling.Infrastructure/Entitlements`) — หน้า Login, การสร้างเอกสาร, การเพิ่มผู้ใช้, LINE webhook และ Background Workers เรียกผ่าน service นี้ทั้งหมด
Tenant เจ้าของแพลตฟอร์ม (`00000000-0000-0000-0000-000000000001`) ไม่ถูกเปิดเผยผ่าน API นี้ และใช้ฟิลด์เดิมเสมอ

**Deploy:** ใน `docker-compose.yml` backend เข้าร่วม external network `senic-internal` ด้วย alias `senic-billing-api` (platform เรียก `http://senic-billing-api:8081`); พอร์ต 8081 ไม่ถูก publish ออก host

> ⚠️ **ก่อน merge เข้า `main` ครั้งแรกหลังมีการเปลี่ยนแปลงนี้:** สร้าง network บน Portainer host ก่อน (ครั้งเดียวต่อ host, subnet เดียวกับที่ `senic-tenants-platform/deploy/docker-compose.yml` ใช้)
> ```
> docker network create --subnet 172.30.0.0/24 senic-internal
> ```
> เพราะ job `deploy` ใน `.github/workflows/ci-cd.yml` ยิง Portainer webhook ทุกครั้งที่ push เข้า `main` — ถ้ายังไม่มี network นี้ `docker compose` จะหยุดด้วย "network senic-internal declared as external, but could not be found" และ image ใหม่จะไม่ถูก deploy (แม้ `EnforceEntitlements=false`)

**ประกาศจาก platform (`supportsAnnouncements: true`):** เก็บในตาราง `PlatformAnnouncements` เดียวกับประกาศของ Super Admin แยกด้วยคอลัมน์ `Source` (`Local` = สร้างในหน้า Super Admin ของ Billing ซึ่งรวมทุกแถวที่มีอยู่ก่อน migration `AddPlatformAnnouncementSourceAndAudience`, `Platform` = ส่งมาจาก platform) พร้อม `PlatformVersion`, `AudiencePlanCodes` และ `AudienceTenantIds`

- API ของ platform เห็นและแก้ไขได้เฉพาะแถว `Platform`; id ที่ชนกับประกาศ `Local` ตอบ 400 `validation_failed` และไม่แตะแถวนั้น ส่วนหน้า Super Admin (`/api/superadmin/announcements`) แสดงแถว `Platform` แบบอ่านอย่างเดียว (แก้ไข/ลบตอบ 409)
- ตรวจ body ตาม schema เท่านั้น: `title` 1-200 และ `message` 1-2000 ตัวอักษร (นับเป็น code point) ห้ามมี NUL; ข้อความที่มีแต่ช่องว่างหรือขึ้นบรรทัดใหม่ถือว่าถูกต้องตาม `minLength: 1` จึงรับและเก็บตามที่ส่งมา
- ผู้รับ: ทั้งสองรายการว่าง = ทุก Tenant; ไม่เช่นนั้น Tenant ต้องอยู่ใน `tenantIds` หรือ `planCode` ของ entitlement ปัจจุบันอยู่ใน `planCodes` (ไม่มี entitlement = ตรงได้เฉพาะ `tenantIds`) แสดงเมื่อ `startsAt <= ตอนนี้ < endsAt` (`endsAt` null = จนกว่าจะถอน); ประกาศ `Local` แสดงทุก Tenant ตามเงื่อนไขเดิม (`IsActive`, ช่วงวันที่รวมวันสิ้นสุด)
- ผู้ใช้ Tenant ดึงจาก `GET /api/announcements/active` ซึ่งใช้ Tenant จาก JWT เท่านั้น และไม่ส่งรายชื่อผู้รับหรือผู้ส่งกลับไป; แบนเนอร์ (`frontend/src/components/layout/AnnouncementBanner.tsx`) แสดงหัวข้อ/ข้อความเป็นข้อความล้วน (ไม่ตีความ HTML, ขึ้นบรรทัดใหม่ด้วย `white-space: pre-line`) การปิดประกาศจาก platform จำต่อผู้ใช้ใน localStorage ด้วย id + version (แก้ไขแล้วจะแสดงอีกครั้ง) ส่วนประกาศ `Local` จำใน sessionStorage ด้วย id เหมือนเดิม
- `DashboardLayout` เปิดค้างตลอด session จึงดึง `/api/announcements/active` ใหม่ทุก 5 นาทีขณะแท็บแสดงอยู่ และเมื่อกลับมาที่แท็บ (focus/visibilitychange) ประกาศที่ถูกถอน (DELETE), เปลี่ยนผู้รับ หรือเพิ่งถึง `startsAt` จึงมีผลโดยไม่ต้องรีโหลด; ประกาศที่เลย `endsAt` หายทันทีด้วย timer ฝั่ง client (platform ไม่รวม `endsAt`, `Local` รวม) ส่วน `startsAt` ให้ server ตัดสินเท่านั้น; การดึงเบื้องหลังข้ามไปเมื่อ token หมดอายุ เพื่อไม่ให้เป็นตัวที่ทำให้ผู้ใช้ถูก logout (`announcementDismissals.ts`: `watchAnnouncements`, `isInWindow`)
- ทุกการเขียนบันทึก `AuditLogs` (`PlatformPutAnnouncement`, `PlatformDeleteAnnouncement`) ภายใต้ Tenant เจ้าของแพลตฟอร์ม

**Legacy import (`supportsLegacyImport: true`, `PlatformIntegrationController.Legacy.cs`):** อ่านอย่างเดียว ไม่เปลี่ยนอะไรใน Billing — platform สร้างแพ็กเกจจาก `/legacy/plans` แล้วให้ Subscription แก่แต่ละ Tenant ตาม `legacy` จากนั้นจึงเปิด `EnforceEntitlements` โดยทุก Tenant ทำได้เท่าเดิมทุกอย่าง เพราะทุกค่าคำนวณผ่านกฎเดียวกับโหมด legacy (`EntitlementService.FromLegacy`)

- `code` ของแพ็กเกจ = `plan-` + `Id` เต็ม 32 hex ตัวเล็ก (ไม่ใช้ชื่อซึ่งแก้ไขได้; 8 ตัวแรกของ id แพ็กเกจที่ seed ไว้ซ้ำกัน) จึงไม่ชนและไม่เปลี่ยน; `limits` มีทั้งสอง limit key เสมอ ค่ามากกว่า 0 = จำกัดตามนั้น, 0 / -1 / ค่าอื่น = ไม่จำกัด (`-1`) ตามที่โหมด legacy ใช้; `features` ว่างเสมอ (`SubscriptionPlan.Features` เป็นแค่ข้อความบนการ์ดราคา); `yearlyPrice` = `YearlyPrice` ถ้ามากกว่า 0, แพ็กเกจฟรี = 0, นอกนั้น `null`
- Tenant ที่ไม่มี `CurrentPlanId` (หรือ id ที่ไม่พบแพ็กเกจ) ได้แพ็กเกจ `no-plan` (ไม่จำกัดทุกอย่าง, `isActive: false`) แทน `legacy: null` เพื่อให้ยังใช้งานได้เท่าเดิมหลังเปิดการบังคับใช้; `no-plan` อยู่ใน `/legacy/plans` เสมอ ดังนั้น `legacy` ของ Billing ไม่เคยเป็น `null` (รวมถึง Tenant ที่ platform สร้าง ซึ่งได้แพ็กเกจที่ onboarding กำหนดให้)
- `status`: ปิดใช้งาน (`IsActive = false`) หรือ `Suspended` ไม่ว่าตัวพิมพ์ใด = `Suspended` (หน้า Login และ worker ปฏิเสธ); นอกนั้นใช้งานได้: `Trial` / `PastDue` คงเดิม, ค่าอื่นทั้งหมด (`Active` หรือคำที่โค้ดไม่เคยเขียน เช่น `Expired`) = `Active` — ข้อต่างเดียวที่ตั้งใจ: Tenant ที่สถานะ `suspended` ตัวพิมพ์อื่น วันนี้ยังสร้างเอกสารผ่าน LINE webhook ได้ (ตรวจแบบตรงตัว) แต่เข้าสู่ระบบไม่ได้ หลัง import จะถูกระงับทั้งหมด
- `validUntil` = วันสิ้นสุดที่โหมด legacy ใช้กับ Tenant วันนี้: Tenant ที่ใช้งานได้และ `SubscriptionValidUntil` ยังไม่ถึง = วันที่นั้น (platform เรียกเก็บรอบต่อไปจากวันนี้); ใช้งานได้แต่เลยวันแล้วหรือไม่มีวันที่ = `null` ("วันนี้ไม่มีวันสิ้นสุด") เพราะโหมด legacy ไม่เคยระงับตามวันที่และไม่มีอะไรเปลี่ยนสถานะเมื่อเลยวัน (onboarding ให้ทุก Tenant เป็น `Active` 30 วัน หลังจากนั้นยังใช้งานต่อได้ตามปกติ) — ถ้าส่งวันที่ที่เลยแล้ว platform จะใช้เป็นวันสิ้นสุด Subscription (`blockAfter` = วันนั้น สำหรับ Trial, วันนั้น + grace สำหรับสถานะอื่น) และ Tenant จะถูกระงับทันทีที่เปิด `EnforceEntitlements`; Tenant ที่ถูกระงับ (`Suspended`) ส่งวันที่จริงเสมอ เพราะสถานะหยุดอยู่แล้ว — ฝั่ง platform ต้อง import `null` เป็นวันสิ้นสุดที่ยังไม่ผ่าน (เช่น ตอนนี้ + 1 รอบบิล) ไม่ใช่วันในอดีต; `billingCycle` และ `price` มาจาก `TenantSubscriptions` แถวล่าสุดที่ชำระแล้ว (`Active`/`Paid`) ของแพ็กเกจปัจจุบัน — `Yearly` หรือ `Monthly` (ค่าอื่นนับเป็นรายเดือนเหมือนตอนต่ออายุ) ราคาคิดแบบเดียวกับ checkout (รายปีใช้ `YearlyPrice` ถ้ามากกว่า 0 ไม่เช่นนั้นใช้ `MonthlyPrice`); ไม่มีแถวดังกล่าว = `null` ทั้งคู่

**Tax ID:** คอลัมน์ `Tenants.TaxId` เก็บได้ 13 ตัวอักษรและห้ามซ้ำกันระหว่าง Tenant — `PUT /tenants/{tenantId}` ตัดขีดและช่องว่างออกก่อน (`0-1055-61234-56-7` → `0105561234567`), ยาวเกิน 13 ตอบ 400 `validation_failed`, ถ้า Tenant อื่นใช้เลขนี้อยู่แล้วตอบ 409 `tax_id_taken` (ทั้งตอนสร้างและตอนแก้ไข; ไม่เปลี่ยนแปลงอะไร)

---

## 6. 📊 Architecture Diagrams (ER & Workflow)

### 🧩 6.1 Database Entity Relationship (ER Diagram)
แผนภาพแสดงความสัมพันธ์ของฐานข้อมูลหลักภายใต้สถาปัตยกรรมแบบ Multi-Tenant:

```mermaid
erDiagram
    TENANT ||--o{ APP_USER : "has employees"
    TENANT ||--o{ TENANT_SUBSCRIPTION : "has plans"
    TENANT ||--o{ CUSTOMER : "has clients"
    TENANT ||--o{ PRODUCT : "has inventory"
    TENANT ||--o{ DOCUMENT_HEADER : "issues"
    
    DOCUMENT_HEADER ||--|{ DOCUMENT_LINE : "contains"
    DOCUMENT_HEADER }o--|| CUSTOMER : "billed to"
    DOCUMENT_LINE }o--|| PRODUCT : "references"
    
    APP_USER {
        Guid Id PK
        Guid TenantId FK
        string Name
        string Email
        string Role
    }
    
    TENANT {
        Guid Id PK
        string CompanyName
        string TaxId
        string LineNotifyToken
    }
    
    DOCUMENT_HEADER {
        Guid Id PK
        string DocumentNumber
        string DocumentType
        decimal GrandTotal
        string Status
    }
    
    DOCUMENT_LINE {
        Guid Id PK
        Guid ProductId FK
        decimal Quantity
        decimal UnitPrice
    }
```

### 🔄 6.2 Core Business Workflow (การออกบิลและรับชำระเงิน)
แผนภาพแสดงกระบวนการทำงานตั้งแต่การสร้างเอกสาร, รับชำระเงินผ่าน Omise และแจ้งเตือนผ่าน LINE:

```mermaid
flowchart TD
    A([SME Staff Login]) --> B{เลือกดำเนินการ}
    B -->|สร้างใบแจ้งหนี้| C[สร้าง Draft Invoice]
    C --> D[เลือก Customer และ Products]
    D --> E[อนุมัติ/ออกเอกสาร (Issue)]
    
    E --> F{วิธีการรับชำระเงิน}
    F -->|โอนเงิน/เงินสด| G[พนักงานยืนยันการรับชำระ]
    F -->|บัตรเครดิต| H[สร้าง Payment Link (Omise)]
    
    H --> I[ลูกค้าปลายทางชำระเงินผ่านระบบ]
    I --> J[Webhook อัปเดตสถานะเป็น Paid อัตโนมัติ]
    
    G --> K[สร้าง Receipt / e-Tax XML]
    J --> K
    
    K --> L[ส่งแจ้งเตือนผ่าน LINE Notify]
    L --> M([เสร็จสิ้นกระบวนการ])
```

---

*(หมายเหตุ: เอกสารฉบับนี้อ้างอิงจากโครงสร้างจริงของ Source Code ปัจจุบัน รวมถึงฟีเจอร์พรีเมียมล่าสุดที่มีการพัฒนาเข้าไป)*
