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
├── .github/workflows/
│   ├── ci.yml                            # ตรวจทุก pull request (backend, frontends, contract, ไฟล์ deploy, migrations)
│   ├── deploy.yml                        # push เข้า main: ci.yml → build images ขึ้น GHCR → deploy ผ่าน Portainer → รอเวอร์ชันใหม่
│   └── portainer-stack.yml               # สร้าง Portainer Git stack ครั้งแรก (กดเอง)
│
└── deploy/                               # ทุกอย่างของการ deploy — คู่มือผู้ดูแลระบบ: deploy/README.md
    ├── docker-compose.yml                # Portainer Git stack (Services, Database, MinIO, Backups)
    ├── docker-compose.admin.yml          # (ทางเลือก) เปิดพอร์ต Database/MinIO เฉพาะ 127.0.0.1 สำหรับงานดูแลระบบ
    ├── stack.env.example                 # แม่แบบ Environment Variables (ไม่มีค่าลับ); ค่าจริงอยู่ใน Environment Variables ของ Stack ใน Portainer
    ├── portainer.mjs                     # create / preflight / deploy / wait-healthy ที่ workflow เรียก
    └── *.test.mjs, check-*.mjs           # ตรวจไฟล์ deploy (node --test deploy/*.test.mjs), ไฟล์ที่ห้าม track, กติกา migration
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
- **Subscription Plans:** ระบบแพ็กเกจค่าบริการรายเดือน (Free, Basic, Pro, Enterprise) ชำระผ่าน PromptPay (Omise) หรือโอนเงิน (ปิดการชำระด้วยบัตรไว้ก่อน)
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
- `GET /api/auth/config` - (ไม่ต้องล็อกอิน) บอกหน้า Login ว่าเปิด Demo Login อยู่หรือไม่ (`demoLoginEnabled`), เปิดรับสมัครองค์กรใหม่หรือไม่ (`signupEnabled`; เป็น `false` ด้วยเมื่อไม่มีแพ็กเกจฟรีที่เปิดใช้งานสำหรับองค์กรใหม่) และลิงก์หน้าสมัครภายนอกเมื่อปิดรับสมัคร (`signupUrl`, เฉพาะ https)
- `POST /api/auth/signup-tenant` - (ไม่ต้องล็อกอิน) สมัครเปิดองค์กรใหม่ — แพ็กเกจกำหนดโดย server เสมอ (`Auth:SelfSignupPlanId` หรือแพ็กเกจฟรีที่ให้สิทธิ์น้อยที่สุด; ไม่มีแพ็กเกจฟรี = 503 `signup_unavailable`) ค่า `planId` จากผู้เรียกถูกละเว้น; ปิดด้วย `Auth:SelfSignupEnabled=false` (403 `signup_closed`) และปิดเสมอเมื่อ `EnforceEntitlements=true` (403 `tenant_managed_by_platform`) โดยไม่บันทึกอะไร
- `POST /api/auth/forgot-password`, `POST /api/auth/reset-password` - คำตอบเหมือนกันทุกกรณี ส่งลิงก์เฉพาะเมื่อมีบัญชีที่ใช้งานอยู่ตรงเพียงบัญชีเดียว (ชื่อผู้ใช้มาก่อนอีเมล); ลิงก์ใช้ได้ครั้งเดียว และการตั้งรหัสผ่านใหม่ทำให้ session เดิมของผู้ใช้นั้นสิ้นสุด
- `POST /api/auth/demo-login` - ใช้ได้เฉพาะเมื่อ Environment เป็น `Development` **และ** ตั้ง `Auth:DemoLoginEnabled=true` (ค่าเริ่มต้นปิด; นอกเหนือจากนี้ตอบ 404)

**ชื่อผู้ใช้ รหัสผ่าน และ Session (มีผลทั้งเมื่อเปิดและปิด `EnforceEntitlements`; รายละเอียดสำหรับผู้ดูแลระบบอยู่ใน `docs/access-release-notes.md`):**

- **ชื่อผู้ใช้ไม่ซ้ำทั้งระบบ:** ทุกเส้นทางที่สร้างผู้ใช้ (สมัครองค์กร, หน้า Super Admin, เชิญพนักงาน, `/api/admin/users`, Integration API) และการเปลี่ยนชื่อผู้ใช้ (`PUT /api/admin/users/{id}` ฟิลด์ `username` โดยผู้ดูแลขององค์กร ซึ่งทำให้ session ของผู้ใช้นั้นสิ้นสุด) เรียก `Usernames.TryReserveAsync` (`SenicBilling.Infrastructure/Auth/Usernames.cs`) ซึ่งเทียบชื่อแบบตัดช่องว่างและไม่สนตัวพิมพ์ รวมผู้ใช้ที่ปิดใช้งานและทุก Tenant และบน PostgreSQL ถือ advisory lock ระดับ transaction (`pg_advisory_xact_lock`) ของชื่อนั้นตั้งแต่ตรวจจนบันทึก ข้อความปฏิเสธไม่บอกว่าใครใช้ชื่อนั้นอยู่ — **ยังไม่มี unique index** (จะเพิ่มในรุ่นถัดไปหลังรายงานชื่อซ้ำว่างแล้ว)
- **ชื่อที่ซ้ำอยู่เดิม:** ไม่ถูกเปลี่ยนชื่อ หน้า Login ตรวจรหัสผ่านกับทุกบัญชีที่ใช้งานอยู่ซึ่งสะกดชื่อตรงกัน (ไม่เกินจำนวนที่กำหนด) และเข้าได้เมื่อรหัสผ่านตรงเพียงบัญชีเดียว ถ้ามีบัญชีที่ใช้งานอยู่สะกดชื่อเหมือนกันทุกตัวอักษรเกิน 5 บัญชี จะไม่มีบัญชีใดเข้าได้ (ต้องแก้ก่อน deploy ตามคู่มือ); รายงานอ่านอย่างเดียว `GET /api/superadmin/users/duplicate-usernames` (แสดงในหน้ารายชื่อองค์กรของ Admin Console)
- **การจำกัดความถี่ (`AuthThrottle`, ตั้งค่าที่ `Auth:Throttling`):** ใส่รหัสผ่านผิด 5 ครั้งต่อชื่อ = พัก 15 วินาที เพิ่มเป็นสองเท่าแต่ไม่เกิน 60 วินาที ความพยายามระหว่างพักไม่ถูกนับและไม่ยืดเวลา ชื่อที่มีและไม่มีอยู่จริงได้คำตอบเหมือนกัน (429 พร้อม `Retry-After`); เบราว์เซอร์ที่เคยเข้าสู่ระบบด้วยชื่อนั้น (cookie ที่ลงลายมือชื่อ ไม่ใช่ token) มีตัวนับของตัวเอง รหัสผ่านผิดจากที่อื่นจึงไม่หยุดเบราว์เซอร์นั้น (cookie ผูกกับ `SecurityStamp` ของบัญชี จึงสิ้นสุดเมื่อรหัสผ่าน สิทธิ์ ชื่อผู้ใช้ หรือสถานะของบัญชีเปลี่ยน และเบราว์เซอร์ที่รู้จักทั้งหมดของชื่อเดียวมีเพดานรวม `KnownBrowserFailuresInTotal`); เบราว์เซอร์ใหม่ต้องรอระหว่างที่มีรหัสผ่านผิดเข้ามาเรื่อย ๆ ทางออกคือลิงก์ "ลืมรหัสผ่าน" (ข้อความ 429 บอกไว้); ชื่อที่หลายบัญชีใช้ร่วมกันไม่มีเบราว์เซอร์ที่รู้จัก รหัสผ่านที่ถูกของชื่อนั้นไม่ถูกนับแต่ไม่ล้างตัวนับ; อีเมลรีเซ็ตและการสมัครองค์กรมีเพดานต่อชั่วโมง (นับเฉพาะการสมัครที่สร้างองค์กรได้จริง); ไม่ใช้ IP เพราะหลัง proxy ทุกคนมีที่อยู่เดียวกัน; เก็บในหน่วยความจำแบบมีขอบเขต (restart แล้วล้าง)
- **รหัสผ่าน:** รหัสผ่านใหม่หรือที่เปลี่ยนต้องยาว 6–200 ตัวอักษร (`PasswordRules`) รหัสผ่านเดิมไม่ถูกตรวจตามกฎนี้ตอนเข้าสู่ระบบ
- **Security stamp:** `AppUsers.SecurityStamp` (nullable, migration `AddUserSecurityStamp`) ถูกเปลี่ยนใน `SenicBillingDbContext.SaveChanges` ทุกครั้งที่ `Username`, `PasswordHash`, `Role` หรือ `IsActive` ของผู้ใช้เปลี่ยน ไม่ว่าจากเส้นทางใด Token เก็บ stamp ไว้ใน claim `sst` และ `SessionValidation` (JWT `OnTokenValidated`) ตรวจกับฐานข้อมูลทุกคำขอ (ค้นด้วย primary key หนึ่งครั้ง; ตรวจไม่ได้ = ปฏิเสธ) Token ที่ออกก่อนรุ่นนี้ไม่มี claim และผู้ใช้ที่ยังไม่เคยเปลี่ยนมี stamp เป็น null จึงใช้งานต่อได้จนกว่าจะหมดอายุหรือผู้ใช้นั้นมีการเปลี่ยนแปลง; ผู้ใช้ที่เปลี่ยนรหัสผ่านของตัวเองได้ token ใหม่ในคำตอบ (`PUT /api/user/change-password`) เบราว์เซอร์นั้นจึงไม่หลุด
- **Support session ("เข้าดูในฐานะองค์กร"):** เพิ่มผู้ใช้ หรือแก้ชื่อผู้ใช้ รหัสผ่าน สิทธิ์ สถานะ อีเมลของผู้ใช้ และอีเมลขององค์กรไม่ได้ (403 `support_cannot_change_access`, กฎอยู่ที่ `PlatformRoles.MayChangeAccess`) เพื่อไม่ให้ session ชั่วคราวกลายเป็นการเข้าถึงถาวร; Audit Log ของสิ่งที่ support session แก้ไขระบุชื่อผู้ดูแลในรูป `operator (as user)` (`PlatformRoles.AuditActor`)
- **SignalR:** `HubSessions` ตรวจการเชื่อมต่อเมื่อเปิด ก่อนทุกการเรียก และทุก 5 วินาที แล้วปิดการเชื่อมต่อที่ session หรือสิทธิ์ใช้งานสิ้นสุดแล้ว
- **Audit Log:** ค่าของฟิลด์ลับ (`PasswordHash`, `PasswordResetTokenHash`, `SecurityStamp`, โทเค็น LINE, คีย์ Push) ไม่ถูกบันทึกในแถวใหม่ (เก็บเฉพาะชื่อฟิลด์) และถูกซ่อนเมื่ออ่าน ค้นหา หรือ export แถวเก่า (`AuditSecrets`) — ไม่ลบหรือแก้ประวัติเดิม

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
- `POST /api/subscriptions/checkout` - เลือกแพ็กเกจฟรี หรือเริ่มชำระเงินผ่าน `promptpay` หรือ `bank_transfer` (ปิดการชำระด้วยบัตรไว้ก่อน)

**เมื่อ `EnforceEntitlements=true` (ยกเว้น Tenant เจ้าของแพลตฟอร์ม ซึ่งใช้ฟิลด์เดิมเสมอ):**

- `GET /api/subscriptions/current` ตอบ `managedByPlatform: true`, `manageUrl` (จาก `PlatformIntegration:ManageUrl`, เฉพาะ https) และ `entitlement` = `{ exists, mayWork, planName, status, blockedReason, validUntil, blockAfter }` — ไม่มี entitlement เป็นสถานะของตัวเอง (`exists: false`, `blockedReason: "no_entitlement"`) ไม่มีค่าที่แต่งขึ้น; `blockedReason` = `status` (สถานะไม่ให้ใช้งาน) หรือ `ended` (เลย `blockAfter`); `usage.maxUsers` / `usage.maxDocumentsPerMonth` เป็น `null` เมื่อไม่จำกัด และอยู่ในคำตอบเสมอ; `availablePlans` ว่าง
- `GET /api/subscriptions/plans` ตอบรายการว่างพร้อม `managedByPlatform: true`
- `POST /api/subscriptions/checkout` ตอบ 403 `tenant_managed_by_platform` ก่อนสร้าง customer, charge หรือแถวใด ๆ ทั้งแพ็กเกจฟรีและเสียเงิน
- การชำระค่าแพ็กเกจที่เริ่มไว้ก่อนเปิดการบังคับใช้ไม่หาย: เมื่อเงินเข้า จะไปอยู่ในรายการ "Payments to review" (เหตุผล `managed_by_platform`) โดยไม่เปลี่ยนฟิลด์แพ็กเกจเดิมและไม่เปลี่ยน entitlement; ยืนยันบิลใน Billing ไม่ได้ (409) ให้บันทึกบน platform หรือคืนเงิน
- การตรวจจำนวนผู้ใช้และเอกสารใช้ limit ของ entitlement
- หน้า Settings (`frontend/src/components/subscription/SubscriptionSummary.tsx`) แสดงแพ็กเกจ สถานะจริง วันสิ้นสุด และ "ไม่จำกัด" เมื่อ limit เป็น null ไม่แสดงราคาหรือปุ่มซื้อ แสดงลิงก์จัดการแพ็กเกจเมื่อตั้งค่าไว้ ไม่เช่นนั้นแสดงข้อความให้ติดต่อผู้ให้บริการ

เมื่อปิดการบังคับใช้ คำตอบและหน้าจอเป็นแบบเดิม ยกเว้น Tenant ที่ไม่มีแพ็กเกจ: `usage` ตอบ limit เป็น `null` และหน้าจอแสดง "ยังไม่ได้กำหนดแพ็กเกจ" (เดิมแสดงชื่อแพ็กเกจและตัวเลขที่ไม่มีอยู่จริง)

**ด่านตรวจกลาง (`TenantGate`, `SenicBilling.API/Security/TenantGate.cs`) — ทำงานเฉพาะเมื่อ `EnforceEntitlements=true`:** middleware หลัง authentication ตรวจทุก endpoint ด้วย `IEntitlementService` ของ Tenant ใน token (ไม่มี cache; ฐานข้อมูลผิดพลาด = ไม่ผ่าน) Tenant ที่ใช้งานไม่ได้ได้ 403 `subscription_inactive` พร้อม `status`, `reason`, `validUntil`, `manageUrl` — ปฏิเสธเป็นค่าเริ่มต้น endpoint ใหม่จึงถูกปิดไปด้วย ยกเว้นรายการสั้น ๆ ใน `TenantGate.AllowedWhenBlocked` (`GET /api/auth/me`, `GET /api/subscriptions/current`, `/plans`, `/status/{id}`, `GET /api/announcements/active`, health) และ endpoint ที่เป็น `[AllowAnonymous]` (Login, รีเซ็ตรหัสผ่าน, webhook, หน้าเอกสาร/ชำระเงินของลูกค้า ซึ่งมีกฎของตัวเอง) ผู้ดูแลแพลตฟอร์มไม่ถูกปิด; session แบบ impersonation อ่าน Tenant ที่ถูกปิดได้อย่างเดียว (การเขียนได้ 403 `support_read_only`) และมีอายุไม่เกิน `ImpersonationMinutes` (ค่าเริ่มต้น 60 นาที) รวมถึงที่ออกจากหน้า Admin Console; Frontend (`SubscriptionGate`) แสดงหน้าอธิบายแทนแอปโดยไม่ logout จึงไม่วนกลับหน้า Login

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
- `POST /api/superadmin/tenants` - สร้างองค์กรใหม่พร้อมผู้ดูแลองค์กร (แพ็กเกจที่ระบุต้องมีอยู่และเปิดใช้งาน)
- `GET /api/superadmin/users/duplicate-usernames` - รายงานชื่อผู้ใช้ที่ซ้ำกันข้ามองค์กร (อ่านอย่างเดียว ไม่เกิน 500 บัญชี)
- `POST /api/superadmin/tenants/{id}/suspend` และ `POST /api/superadmin/tenants/{id}/activate` - ระงับการเข้าถึง (Suspend) หรือเปิดใช้งาน Tenant
- `PUT /api/superadmin/tenants/{id}/plan` - กำหนดแพ็กเกจให้ Tenant — ไม่ยกเลิกการระงับ (องค์กรที่ถูกระงับหรือปิดใช้งานได้ 409 `tenant_blocked` ต้อง activate ก่อน), ใช้ lock เดียวกับการชำระเงิน และบันทึก Audit Log `AssignTenantPlan`
- เมื่อ `EnforceEntitlements=true`: สร้างองค์กร, กำหนดแพ็กเกจ, suspend/activate และยืนยันบิลค่าบริการ ตอบ 409 `tenant_managed_by_platform` โดยไม่เปลี่ยนอะไร หน้า Admin Console แสดงสิทธิ์ใช้งานจริงจาก entitlement แบบอ่านอย่างเดียว (`managedByPlatform: true`)
- `POST /api/superadmin/tenants/{id}/impersonate` - ออกโทเค็นเข้าดูในฐานะองค์กร (บันทึก Audit Log)
- `GET, POST /api/superadmin/plans`, `PUT /api/superadmin/plans/{id}` - จัดการราคาแพ็กเกจ (Subscription Plans)
- `GET /api/superadmin/billing/stats`, `GET /api/superadmin/billing/invoices` - สถิติรายได้และใบแจ้งหนี้ค่าบริการ
- `POST /api/superadmin/billing/invoices/{id}/mark-paid` - บันทึกรับชำระใบแจ้งหนี้ค่าบริการด้วยมือ

> การบันทึกรับชำระเอกสารด้วยมือ การยกเลิกเอกสาร และ Bank Reconciliation ของ Tenant ทำงานใน `DocumentPayments.InLockAsync` ซึ่งใช้ row lock ของเอกสารเดียวกับการชำระออนไลน์ จึงไม่แข่งกับ webhook: อ่านเอกสารใหม่หลังได้ lock แล้วตัดสินใจอีกครั้ง (ยกเลิกเอกสารที่เพิ่งได้รับชำระ = 409)
- `GET, POST /api/superadmin/announcements`, `PUT, DELETE /api/superadmin/announcements/{id}` - ประกาศถึงทุก Tenant (ประกาศที่มาจาก senic-tenants-platform แสดงแบบอ่านอย่างเดียว แก้ไข/ลบตอบ 409)

> หมายเหตุ: `/api/admin/users` และ `/api/admin/roles` เป็นการจัดการผู้ใช้/สิทธิ์ **ภายในองค์กรของตนเอง** (Role Admin) ไม่ใช่ของ Super Admin

### 🔗 9. Platform Integration API (`/internal/platform/v1`)
API สำหรับให้ **senic-tenants-platform** (ระบบกลางที่ดูแลลูกค้า แพ็กเกจ และ Subscription ของทุกผลิตภัณฑ์) เรียกเข้ามาจัดการ Tenant ของ Billing
สัญญา (contract) และกฎความปลอดภัยอยู่ใน repo `senic-tenants-platform`: `contracts/product-integration.v1.yaml` และ `docs/integration-security.md`

| Method | Path | หน้าที่ |
|--------|------|---------|
| `GET` | `/capabilities` | product = `billing`, ownerLoginField = `username`, limit keys = `max_users`, `max_documents_per_month`, feature keys = ไม่มี, `supportsLegacyImport: true`, `supportsOwnerRecovery: false` |
| `GET` | `/tenants?page=&pageSize=` | รายชื่อ Tenant ทั้งหมด (ไม่รวม Tenant เจ้าของแพลตฟอร์ม) พร้อม `legacy`; `entitlement: null` ถ้ายังไม่เคยได้รับ |
| `GET` | `/tenants/{tenantId}` | ข้อมูล Tenant + `legacy` + entitlement ปัจจุบัน |
| `GET` | `/legacy/plans` | แพ็กเกจเดิมของ Billing ทุกตัว (รวมที่ปิดขายแล้ว) + `no-plan` สำหรับให้ platform import — อ่านอย่างเดียว |
| `PUT` | `/tenants/{tenantId}` | สร้าง Tenant (ต้องมี `owner`; ไม่ได้รับแพ็กเกจเดิมของ Billing — `CurrentPlanId` และ `SubscriptionValidUntil` เป็น null, `legacy` = `no-plan`) หรือแก้ไขข้อมูลโปรไฟล์; 409 `owner_login_taken` ถ้า username ซ้ำ, 409 `tax_id_taken` ถ้า Tenant อื่นใช้ Tax ID นี้อยู่ |
| `PUT` | `/tenants/{tenantId}/entitlement` | แทนที่ entitlement — เก็บเฉพาะ `version` ที่สูงกว่าเดิม |
| `GET` | `/tenants/{tenantId}/usage` | ผู้ใช้ที่เปิดใช้งาน และจำนวนเอกสารเดือนนี้ (นับแบบเดียวกับการตรวจโควต้า) |
| `POST` | `/tenants/{tenantId}/impersonation` | ออกลิงก์เข้าสู่ระบบอายุสั้น (ค่าเริ่มต้น 60 นาที) ให้ผู้ดูแลแพลตฟอร์ม |
| `GET` | `/announcements` | ประกาศทั้งหมดที่ platform ส่งมา (ไม่รวมประกาศที่ Super Admin ของ Billing สร้างเอง) |
| `PUT` | `/announcements/{announcementId}` | สร้าง/แทนที่ประกาศจาก platform — เก็บเฉพาะ `version` ที่สูงกว่าเดิม (ต่ำกว่าหรือเท่ากันไม่เปลี่ยนอะไร ตอบสิ่งที่เก็บอยู่) |
| `DELETE` | `/announcements/{announcementId}` | ถอนประกาศ ตอบ 204 เสมอ (รวมถึง id ที่ไม่รู้จัก) |

**การเข้าถึง (4 ชั้น):** (1) nginx ของทั้งสอง Frontend ตอบ 404 ให้ `/internal/` (2) Backend ตอบเฉพาะบน Internal Port (ค่าเริ่มต้น 8081 ซึ่งไม่ publish ออก host; บนพอร์ตนี้มีแค่ API นี้กับ `/health`) (3) ที่อยู่ผู้เรียก (TCP peer จริง ไม่ดู `X-Forwarded-For`) ต้องอยู่ใน `AllowedNetworks` (4) Header `X-Platform-Key` ต้องตรงกับ SHA-256 hash ที่ตั้งไว้ — ข้อ 2–3 ตอบ 404, ข้อ 4 ตอบ 401 ถ้าไม่ได้ตั้ง hash ไว้เลย API นี้ปิด (404 ทั้งหมด)
ทุกการเขียนถูกบันทึกลง `AuditLogs` โดยชื่อผู้ใช้เป็น `platform:<X-Platform-Actor>`

**การตั้งค่า (`PlatformIntegration`, ดู `deploy/stack.env.example`):**

| Key | ค่าเริ่มต้น | ความหมาย |
|-----|-------------|----------|
| `InternalPort` | `8081` | พอร์ตภายในสำหรับ API นี้ |
| `AllowedNetworks` | ว่าง (ไม่อนุญาตใคร) | CIDR หรือ IP ของ platform backend บน network `senic-internal` |
| `KeyHashes` | ว่าง (API ปิด) | รายการ SHA-256 hex ของ service key (หลายค่าได้เพื่อหมุนเวียนคีย์) |
| `ManageUrl` | ว่าง | หน้า https ที่ลูกค้าใช้จัดการแพ็กเกจหรือขอความช่วยเหลือ แสดงเฉพาะเมื่อ `EnforceEntitlements=true` (ค่าอื่นที่ไม่ใช่ https ถูกละเว้น) |
| `ImpersonationMinutes` | `60` | อายุของลิงก์เข้าสู่ระบบแทนองค์กร และเมื่อ `EnforceEntitlements=true` เป็นอายุสูงสุดของ "sign in as" จาก Admin Console ด้วย |
| `EnforceEntitlements` | `false` | `false` = บังคับใช้จากฟิลด์เดิม (`Tenant.IsActive`, `SubscriptionStatus`, `CurrentPlan`) เหมือนที่ผ่านมา; `true` = บังคับใช้จาก entitlement ที่ platform ส่งมา (ไม่มี entitlement / สถานะ Suspended, Cancelled, Expired / เลย `blockAfter` = ใช้งานไม่ได้) |

การตัดสินว่า Tenant "ใช้งานได้หรือไม่ และมีโควต้าเท่าไร" อยู่ที่เดียวคือ `IEntitlementService` (`SenicBilling.Infrastructure/Entitlements`) — หน้า Login, การสร้างเอกสาร, การเพิ่มผู้ใช้, LINE webhook และ Background Workers เรียกผ่าน service นี้ทั้งหมด
Tenant เจ้าของแพลตฟอร์ม (`00000000-0000-0000-0000-000000000001`) ไม่ถูกเปิดเผยผ่าน API นี้ และใช้ฟิลด์เดิมเสมอ

**Deploy:** ใน `deploy/docker-compose.yml` backend เข้าร่วม external network `senic-internal` ด้วย alias `senic-billing-api` (platform เรียก `http://senic-billing-api:8081`); พอร์ต 8081 ไม่ถูก publish ออก host

> ⚠️ **ก่อน merge เข้า `main` ครั้งแรกหลังมีการเปลี่ยนแปลงนี้:** สร้าง network บน Portainer host ก่อน (ครั้งเดียวต่อ host, subnet เดียวกับที่ `senic-tenants-platform/deploy/docker-compose.yml` ใช้)
> ```
> docker network create --subnet 172.30.0.0/24 senic-internal
> ```
> เพราะ job `deploy` ใน `.github/workflows/deploy.yml` redeploy stack ทุกครั้งที่ push เข้า `main` (เมื่อตั้งค่าการเชื่อม Portainer แล้ว; ดู `deploy/README.md`) — ถ้ายังไม่มี network นี้ `docker compose` จะหยุดด้วย "network senic-internal declared as external, but could not be found" และ image ใหม่จะไม่ถูก deploy (แม้ `EnforceEntitlements=false`)

**ประกาศจาก platform (`supportsAnnouncements: true`):** เก็บในตาราง `PlatformAnnouncements` เดียวกับประกาศของ Super Admin แยกด้วยคอลัมน์ `Source` (`Local` = สร้างในหน้า Super Admin ของ Billing ซึ่งรวมทุกแถวที่มีอยู่ก่อน migration `AddPlatformAnnouncementSourceAndAudience`, `Platform` = ส่งมาจาก platform) พร้อม `PlatformVersion`, `AudiencePlanCodes` และ `AudienceTenantIds`

- API ของ platform เห็นและแก้ไขได้เฉพาะแถว `Platform`; id ที่ชนกับประกาศ `Local` ตอบ 400 `validation_failed` และไม่แตะแถวนั้น ส่วนหน้า Super Admin (`/api/superadmin/announcements`) แสดงแถว `Platform` แบบอ่านอย่างเดียว (แก้ไข/ลบตอบ 409)
- ตรวจ body ตาม schema เท่านั้น: `title` 1-200 และ `message` 1-2000 ตัวอักษร (นับเป็น code point) ห้ามมี NUL; ข้อความที่มีแต่ช่องว่างหรือขึ้นบรรทัดใหม่ถือว่าถูกต้องตาม `minLength: 1` จึงรับและเก็บตามที่ส่งมา
- ผู้รับ: ทั้งสองรายการว่าง = ทุก Tenant; ไม่เช่นนั้น Tenant ต้องอยู่ใน `tenantIds` หรือ `planCode` ของ entitlement ปัจจุบันอยู่ใน `planCodes` (ไม่มี entitlement = ตรงได้เฉพาะ `tenantIds`) แสดงเมื่อ `startsAt <= ตอนนี้ < endsAt` (`endsAt` null = จนกว่าจะถอน); ประกาศ `Local` แสดงทุก Tenant ตามเงื่อนไขเดิม (`IsActive`, ช่วงวันที่รวมวันสิ้นสุด)
- ผู้ใช้ Tenant ดึงจาก `GET /api/announcements/active` ซึ่งใช้ Tenant จาก JWT เท่านั้น และไม่ส่งรายชื่อผู้รับหรือผู้ส่งกลับไป; แบนเนอร์ (`frontend/src/components/layout/AnnouncementBanner.tsx`) แสดงหัวข้อ/ข้อความเป็นข้อความล้วน (ไม่ตีความ HTML, ขึ้นบรรทัดใหม่ด้วย `white-space: pre-line`) การปิดประกาศจาก platform จำต่อผู้ใช้ใน localStorage ด้วย id + version (แก้ไขแล้วจะแสดงอีกครั้ง) ส่วนประกาศ `Local` จำใน sessionStorage ด้วย id เหมือนเดิม
- `DashboardLayout` เปิดค้างตลอด session จึงดึง `/api/announcements/active` ใหม่ทุก 5 นาทีขณะแท็บแสดงอยู่ และเมื่อกลับมาที่แท็บ (focus/visibilitychange) ประกาศที่ถูกถอน (DELETE), เปลี่ยนผู้รับ หรือเพิ่งถึง `startsAt` จึงมีผลโดยไม่ต้องรีโหลด; ประกาศที่เลย `endsAt` หายทันทีด้วย timer ฝั่ง client (platform ไม่รวม `endsAt`, `Local` รวม) ส่วน `startsAt` ให้ server ตัดสินเท่านั้น; การดึงเบื้องหลังข้ามไปเมื่อ token หมดอายุ เพื่อไม่ให้เป็นตัวที่ทำให้ผู้ใช้ถูก logout (`announcementDismissals.ts`: `watchAnnouncements`, `isInWindow`)
- ทุกการเขียนบันทึก `AuditLogs` (`PlatformPutAnnouncement`, `PlatformDeleteAnnouncement`) ภายใต้ Tenant เจ้าของแพลตฟอร์ม

**Legacy import (`supportsLegacyImport: true`, `PlatformIntegrationController.Legacy.cs`):** อ่านอย่างเดียว ไม่เปลี่ยนอะไรใน Billing — platform สร้างแพ็กเกจจาก `/legacy/plans` แล้วให้ Subscription แก่แต่ละ Tenant ตาม `legacy` จากนั้นจึงเปิด `EnforceEntitlements` โดยทุก Tenant ทำได้เท่าเดิมทุกอย่าง เพราะทุกค่าคำนวณผ่านกฎเดียวกับโหมด legacy (`EntitlementService.FromLegacy`)

- `code` ของแพ็กเกจ = `plan-` + `Id` เต็ม 32 hex ตัวเล็ก (ไม่ใช้ชื่อซึ่งแก้ไขได้; 8 ตัวแรกของ id แพ็กเกจที่ seed ไว้ซ้ำกัน) จึงไม่ชนและไม่เปลี่ยน; `limits` มีทั้งสอง limit key เสมอ ค่ามากกว่า 0 = จำกัดตามนั้น, 0 / -1 / ค่าอื่น = ไม่จำกัด (`-1`) ตามที่โหมด legacy ใช้; `features` ว่างเสมอ (`SubscriptionPlan.Features` เป็นแค่ข้อความบนการ์ดราคา); `yearlyPrice` = `YearlyPrice` ถ้ามากกว่า 0, แพ็กเกจฟรี = 0, นอกนั้น `null`
- Tenant ที่ไม่มี `CurrentPlanId` (หรือ id ที่ไม่พบแพ็กเกจ) ได้แพ็กเกจ `no-plan` (ไม่จำกัดทุกอย่าง, `isActive: false`) แทน `legacy: null` เพื่อให้ยังใช้งานได้เท่าเดิมหลังเปิดการบังคับใช้; `no-plan` อยู่ใน `/legacy/plans` เสมอ ดังนั้น `legacy` ของ Billing ไม่เคยเป็น `null` — Tenant ที่ platform สร้างไม่ได้รับแพ็กเกจเดิม (`TenantOnboardingHelper` รับ `assignDefaultPlan: false` เฉพาะจาก Integration API) จึงได้ `no-plan`, สถานะ `Active`, ไม่มีวันสิ้นสุด; `legacy` บอกค่าฟิลด์เดิมของ Billing เท่านั้น ไม่ได้ยืนยันว่า Tenant มีอยู่ก่อน platform; ถ้าปิดการบังคับใช้ภายหลัง Tenant เหล่านี้ใช้งานได้โดยไม่มี limit ของแพ็กเกจ (การสมัครผ่านหน้า Login และหน้า Super Admin ยังได้แพ็กเกจตามเดิม)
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
    F -->|PromptPay| H[ลูกค้าเปิดหน้าเอกสารและสแกน QR (Omise)]
    
    H --> I[ลูกค้าปลายทางชำระเงินผ่านระบบ]
    I --> J[Webhook อัปเดตสถานะเป็น Paid อัตโนมัติ]
    
    G --> K[สร้าง Receipt / e-Tax XML]
    J --> K
    
    K --> L[ส่งแจ้งเตือนผ่าน LINE Notify]
    L --> M([เสร็จสิ้นกระบวนการ])
```

---

*(หมายเหตุ: เอกสารฉบับนี้อ้างอิงจากโครงสร้างจริงของ Source Code ปัจจุบัน รวมถึงฟีเจอร์พรีเมียมล่าสุดที่มีการพัฒนาเข้าไป)*
