import { createContext, useContext, useState, useEffect, type ReactNode } from 'react';

export type AdminLocale = 'th' | 'en';

export interface AdminTranslations {
  login: {
    subtitle: string;
    usernameLabel: string;
    passwordLabel: string;
    signingIn: string;
    signInBtn: string;
    demoSignInBtn: string;
    onlyPlatformAdmin: string;
    invalidResponse: string;
    loginFailed: string;
    demoFailed: string;
  };
  nav: {
    dashboard: string;
    tenants: string;
    packages: string;
    invoices: string;
    announcements: string;
    logout: string;
    switchLocaleLabel: string;
    openMenuAria: string;
    closeMenuAria: string;
    offlineBanner: string;
  };
  dashboard: {
    loading: string;
    title: string;
    totalTenantsLabel: string;
    activeTenantsChange: (count: number) => string;
    totalUsersLabel: string;
    totalUsersChange: string;
    mrrLabel: string;
    mrrChange: string;
    mrrOnPlatform: string;
    systemStatusLabel: string;
    recentTxTitle: string;
    colTenant: string;
    colPlan: string;
    colPeriod: string;
    colAmount: string;
    colStatus: string;
    noRecentTx: string;
  };
  tenants: {
    title: string;
    searchPlaceholder: string;
    colOrg: string;
    colPlan: string;
    colUsage: string;
    colStatus: string;
    colManage: string;
    selectPlanLabel: string;
    usersShort: string;
    docsShort: string;
    unlimited: string;
    impersonateBtn: string;
    impersonatingBtn: string;
    impersonateMissingToken: string;
    impersonateCopiedNotice: (name: string) => string;
    impersonateOpenedNotice: (name: string) => string;
    impersonateFailedNotice: (name: string) => string;
    suspendBtn: string;
    activateBtn: string;
    loading: string;
    empty: string;
    createBtn: string;
    createModalTitle: string;
    companyNameLabel: string;
    taxIdLabel: string;
    emailLabel: string;
    phoneLabel: string;
    addressLabel: string;
    adminUsernameLabel: string;
    adminPasswordLabel: string;
    adminDisplayNameLabel: string;
    planLabel: string;
    createSubmitBtn: string;
    creatingBtn: string;
    cancelBtn: string;
    createSuccessNotice: (name: string) => string;
    createFailedNotice: string;
    changeFailedNotice: string;
    managedNotice: string;
    noEntitlement: string;
    endedStatus: (status: string) => string;
  };
  duplicates: {
    title: (count: number) => string;
    help: string;
    truncated: string;
    active: string;
    inactive: string;
    lastLogin: (date: string) => string;
    failed: string;
  };
  packages: {
    managedNotice: string;
    title: string;
    subtitle: string;
    createBtn: string;
    perMonth: string;
    yearlyLine: (price: string) => string;
    maxUsersLabel: string;
    maxDocsLabel: string;
    unlimited: string;
    usersSuffix: string;
    docsSuffix: string;
    editBtn: string;
    empty: string;
    modalEditTitle: string;
    modalCreateTitle: string;
    planNameLabel: string;
    monthlyPriceLabel: string;
    yearlyPriceLabel: string;
    maxUsersInputLabel: string;
    maxDocsInputLabel: string;
    featuresInputLabel: string;
    activeCheckboxLabel: string;
    cancelBtn: string;
    savingBtn: string;
    saveBtn: string;
    saveFailed: string;
  };
  invoices: {
    title: string;
    subtitle: string;
    filteredTotalLabel: string;
    searchPlaceholder: string;
    filterAria: string;
    filterAll: string;
    colTenant: string;
    colPlan: string;
    colAmount: string;
    colPeriod: string;
    colStatus: string;
    colManage: string;
    confirmPaidBtn: string;
    updatingBtn: string;
    paidDone: string;
    managedBill: string;
    markPaidFailed: string;
    /** Texts for the error codes of the API. */
    errors: Record<string, string>;
    cycles: Record<string, string>;
    decisions: Record<string, string>;
    colBill: string;
    billId: string;
    billReference: string;
    openReviewBadge: string;
    openReviewWarning: string;
    cancelBtn: string;
    confirmOutsideTitle: string;
    confirmOutsideNote: string;
    confirmReviewBtn: string;
    confirmReviewTitle: string;
    confirmReviewNote: string;
    confirmPeriodNote: string;
    currentEndDate: string;
    confirmedNotice: string;
    unchangedNotice: string;
    amountReceived: string;
    amountExpected: string;
    amountNotKnown: string;
    amountConfirmedLabel: string;
    reviewColFor: string;
    reviewLoadFailed: string;
    purposeBill: string;
    purposeDocument: string;
    notFound: string;
    resolveBtn: string;
    resolveTitle: string;
    resolveNote: string;
    resolveSubmitBtn: string;
    resolvedNotice: string;
    decisionLabel: string;
    decisionPlaceholder: string;
    referenceLabel: string;
    referenceHint: string;
    previousPage: string;
    nextPage: string;
    reviewTitle: string;
    reviewSubtitle: string;
    reviewColReference: string;
    reviewColReason: string;
    reviewColDate: string;
    reviewReasons: Record<string, string>;
    loading: string;
    empty: string;
  };
  announcements: {
    title: string;
    subtitle: string;
    createBtn: string;
    loading: string;
    empty: string;
    statusActive: string;
    statusClosed: string;
    createdAtPrefix: string;
    startsAtPrefix: string;
    endsAtPrefix: string;
    editTitle: string;
    deleteTitle: string;
    modalEditTitle: string;
    modalCreateTitle: string;
    titleLabel: string;
    messageLabel: string;
    severityLabel: string;
    severityInfo: string;
    severityWarning: string;
    severityCritical: string;
    activeCheckboxLabel: string;
    startsAtLabel: string;
    endsAtLabel: string;
    cancelBtn: string;
    savingBtn: string;
    saveBtn: string;
    sourcePlatformBadge: string;
    platformReadOnlyNote: string;
    versionLabel: (version: number) => string;
    audienceEveryone: string;
    audiencePlans: (codes: string) => string;
    audienceTenants: (count: number) => string;
  };
}

// eslint-disable-next-line react-refresh/only-export-components
export const ADMIN_RESOURCES: Record<AdminLocale, AdminTranslations> = {
  th: {
    login: {
      subtitle: 'เข้าสู่ระบบจัดการแพลตฟอร์ม SaaS Multi-Tenant',
      usernameLabel: 'ชื่อผู้ใช้ (Admin)',
      passwordLabel: 'รหัสผ่าน',
      signingIn: 'กำลังเข้าสู่ระบบ...',
      signInBtn: 'เข้าสู่ระบบ',
      demoSignInBtn: 'เข้าสู่ระบบด่วน (Demo Super Admin)',
      onlyPlatformAdmin: 'บัญชีนี้ไม่มีสิทธิ์ผู้ดูแลแพลตฟอร์ม (Super Admin)',
      invalidResponse: 'ข้อมูลเข้าสู่ระบบไม่ถูกต้อง',
      loginFailed: 'ไม่สามารถเข้าสู่ระบบได้ กรุณาตรวจสอบชื่อผู้ใช้และรหัสผ่าน',
      demoFailed: 'ไม่สามารถเข้าสู่ระบบ Demo ได้',
    },
    nav: {
      dashboard: 'ภาพรวม (Dashboard)',
      tenants: 'ผู้ใช้บริการ (Tenants)',
      packages: 'แพ็กเกจราคา (Packages)',
      invoices: 'บิลค่าบริการ SaaS',
      announcements: 'ประกาศส่วนกลาง',
      logout: 'ออกจากระบบ',
      switchLocaleLabel: 'เปลี่ยนภาษา / Switch Language',
      openMenuAria: 'เปิดเมนูนำทาง',
      closeMenuAria: 'ปิดเมนูนำทาง',
      offlineBanner: 'ออฟไลน์ — ไม่พบการเชื่อมต่ออินเทอร์เน็ต กรุณาตรวจสอบเครือข่าย',
    },
    dashboard: {
      loading: 'กำลังโหลดข้อมูล...',
      title: 'ภาพรวมระบบ (Platform Dashboard)',
      totalTenantsLabel: 'ผู้ใช้บริการทั้งหมด (Tenants)',
      activeTenantsChange: (count) => `เปิดใช้งาน ${count} องค์กร`,
      totalUsersLabel: 'ผู้ใช้งานระบบ (Total Users)',
      totalUsersChange: 'ทุกองค์กรรวมกัน',
      mrrLabel: 'รายได้รายเดือน (MRR)',
      mrrChange: 'จากแพ็กเกจที่เปิดใช้งาน',
      mrrOnPlatform: 'ดูรายได้บนระบบกลาง',
      systemStatusLabel: 'สถานะระบบ (System Status)',
      recentTxTitle: 'ประวัติการสมัครและต่ออายุแพ็กเกจล่าสุด (Recent SaaS Subscriptions)',
      colTenant: 'องค์กร (Tenant)',
      colPlan: 'แพ็กเกจ',
      colPeriod: 'วันที่เริ่ม - สิ้นสุด',
      colAmount: 'ค่าบริการ (บาท)',
      colStatus: 'สถานะ',
      noRecentTx: 'ยังไม่มีรายการสมัครแพ็กเกจ',
    },
    tenants: {
      title: 'ผู้ใช้บริการ (Tenants)',
      searchPlaceholder: 'ค้นหาชื่อบริษัท หรืออีเมล...',
      colOrg: 'ชื่อบริษัท',
      colPlan: 'แพ็กเกจปัจจุบัน',
      colUsage: 'การใช้งานโควต้า (เดือนนี้)',
      colStatus: 'สถานะ',
      colManage: 'จัดการ',
      selectPlanLabel: 'เลือกแพ็กเกจ',
      usersShort: 'ผู้ใช้',
      docsShort: 'บิลเดือนนี้',
      unlimited: 'ไม่จำกัด',
      impersonateBtn: 'เข้าดูในฐานะองค์กร',
      impersonatingBtn: 'กำลังสร้าง...',
      impersonateMissingToken: 'ไม่สามารถออกโทเค็นเข้าดูองค์กรได้',
      impersonateCopiedNotice: (name) => `สร้างลิงก์เข้าดู ${name} สำเร็จและคัดลอกไว้แล้ว (เบราว์เซอร์บล็อกหน้าต่างใหม่)`,
      impersonateOpenedNotice: (name) => `เปิดหน้าต่างเข้าดูองค์กร ${name} แล้ว (บันทึก Audit Log เรียบร้อย)`,
      impersonateFailedNotice: (name) => `ไม่สามารถเข้าดูองค์กร ${name} ได้`,
      suspendBtn: 'ระงับการใช้งาน',
      activateBtn: 'เปิดใช้งาน',
      loading: 'กำลังโหลดข้อมูล...',
      empty: 'ไม่พบข้อมูลองค์กร',
      createBtn: 'เพิ่มองค์กรใหม่',
      createModalTitle: 'สร้างองค์กรลูกค้าใหม่ (Provision Tenant)',
      companyNameLabel: 'ชื่อบริษัท / องค์กร *',
      taxIdLabel: 'เลขประจำตัวผู้เสียภาษี',
      emailLabel: 'อีเมลติดต่อ',
      phoneLabel: 'เบอร์โทรศัพท์',
      addressLabel: 'ที่อยู่บริษัท',
      adminUsernameLabel: 'ชื่อผู้ใช้ผู้ดูแล (Admin) *',
      adminPasswordLabel: 'รหัสผ่านเริ่มต้น *',
      adminDisplayNameLabel: 'ชื่อแสดงผล (Display Name)',
      planLabel: 'แพ็กเกจเริ่มต้น',
      createSubmitBtn: 'สร้างองค์กรใหม่',
      creatingBtn: 'กำลังสร้างองค์กร...',
      cancelBtn: 'ยกเลิก',
      createSuccessNotice: (name) => `สร้างองค์กร "${name}" พร้อมคลังหลักและผังบัญชีเริ่มต้นสำเร็จ`,
      createFailedNotice: 'ไม่สามารถสร้างองค์กรได้ กรุณาตรวจสอบข้อมูลและลองอีกครั้ง',
      changeFailedNotice: 'เปลี่ยนแปลงไม่สำเร็จ กรุณาลองอีกครั้ง',
      managedNotice: 'องค์กร แพ็กเกจ และสถานะจัดการบนระบบกลาง หน้านี้แสดงสิทธิ์ใช้งานจริงที่ได้รับจากระบบกลาง และใช้ดูข้อมูลได้อย่างเดียว',
      noEntitlement: 'ยังไม่ได้รับสิทธิ์ใช้งาน',
      endedStatus: (status) => `${status} (หมดเวลาใช้งานแล้ว)`,
    },
    duplicates: {
      title: (count) => `ชื่อผู้ใช้ที่ซ้ำกัน ${count} ชื่อ`,
      help: 'บัญชีเหล่านี้ใช้ชื่อซ้ำกันมาก่อนที่ระบบจะกำหนดให้ชื่อไม่ซ้ำ ถ้ารหัสผ่านไม่เหมือนกันก็ยังเข้าสู่ระบบได้ แต่ขอลิงก์ตั้งรหัสผ่านใหม่ด้วยชื่อที่ซ้ำไม่ได้ กรุณาตกลงกับแต่ละองค์กรก่อนแก้ไข ระบบไม่เปลี่ยนชื่อให้เอง ผู้ดูแลขององค์กรเปลี่ยนชื่อผู้ใช้ได้ที่หน้าจัดการผู้ใช้งานขององค์กร (ดูหัวข้อ 4 ของคู่มือ access release)',
      truncated: 'แสดงเพียงบางส่วน กรุณาใช้คำสั่งในคู่มือเพื่อดูรายการทั้งหมด',
      active: 'ใช้งานอยู่',
      inactive: 'ปิดใช้งาน',
      lastLogin: (date) => `เข้าสู่ระบบล่าสุด ${date}`,
      failed: 'ตรวจสอบชื่อผู้ใช้ที่ซ้ำกันไม่สำเร็จ กรุณาโหลดหน้านี้ใหม่',
    },
    packages: {
      managedNotice: 'แพ็กเกจในหน้านี้ไม่มีผลต่อองค์กรที่จัดการบนระบบกลาง กรุณาจัดการแพ็กเกจบนระบบกลาง',
      title: 'แพ็กเกจราคา (Subscription Plans)',
      subtitle: 'จัดการแพ็กเกจและข้อจำกัด Quota ของแต่ละระดับ',
      createBtn: 'เพิ่มแพ็กเกจใหม่',
      perMonth: '/เดือน',
      yearlyLine: (price) => `หรือ ฿${price}/ปี`,
      maxUsersLabel: 'ผู้ใช้งานสูงสุด',
      maxDocsLabel: 'โควต้าเอกสารรายเดือน',
      unlimited: 'ไม่จำกัด',
      usersSuffix: 'บัญชี',
      docsSuffix: 'ใบ',
      editBtn: 'แก้ไขแพ็กเกจ',
      empty: 'ยังไม่มีข้อมูลแพ็กเกจ',
      modalEditTitle: 'แก้ไขแพ็กเกจ',
      modalCreateTitle: 'เพิ่มแพ็กเกจใหม่',
      planNameLabel: 'ชื่อแพ็กเกจ *',
      monthlyPriceLabel: 'ราคารายเดือน (บาท)',
      yearlyPriceLabel: 'ราคารายปี (บาท)',
      maxUsersInputLabel: 'ผู้ใช้งานสูงสุด (-1 = ไม่จำกัด)',
      maxDocsInputLabel: 'โควต้าเอกสาร/เดือน (-1 = ไม่จำกัด)',
      featuresInputLabel: 'ฟีเจอร์ (JSON Array)',
      activeCheckboxLabel: 'เปิดใช้งานแพ็กเกจนี้ (Active)',
      cancelBtn: 'ยกเลิก',
      savingBtn: 'กำลังบันทึก...',
      saveBtn: 'บันทึกแพ็กเกจ',
      saveFailed: 'ไม่สามารถบันทึกแพ็กเกจได้',
    },
    invoices: {
      title: 'บิลค่าบริการแพ็กเกจ (SaaS Billing Invoices)',
      subtitle: 'ตรวจสอบประวัติการสมัครและต่ออายุแพ็กเกจขององค์กรลูกค้าทั้งหมด',
      filteredTotalLabel: 'ยอดรวมในหน้านี้ (ราคาปัจจุบัน)',
      searchPlaceholder: 'ค้นหาบริษัท แพ็กเกจ รหัสบิล รหัส Omise หรือเลขอ้างอิงการโอน...',
      filterAria: 'กรองสถานะบิล',
      filterAll: 'ทุกสถานะ',
      colTenant: 'องค์กร (Tenant)',
      colPlan: 'แพ็กเกจ',
      colAmount: 'ราคาแพ็กเกจปัจจุบัน',
      colPeriod: 'รอบอายุการใช้งาน',
      colStatus: 'สถานะ',
      colManage: 'การจัดการ',
      confirmPaidBtn: 'ยืนยันชำระเงิน',
      updatingBtn: 'กำลังบันทึก...',
      paidDone: 'ชำระแล้ว',
      managedBill: 'จัดการบนระบบกลาง',
      markPaidFailed: 'ไม่สามารถอัปเดตสถานะการชำระเงินได้',
      errors: {
        tenant_managed_by_platform: 'แพ็กเกจขององค์กรนี้จัดการบนระบบกลาง จึงยืนยันบิลที่นี่ไม่ได้ กรุณาบันทึกการชำระเงินบนระบบกลางหรือคืนเงิน',
        tenant_blocked: 'องค์กรนี้ถูกระงับหรือปิดใช้งานอยู่ กรุณาเปิดใช้งานองค์กรก่อนยืนยันการชำระเงิน',
        not_pending: 'บิลนี้ไม่ได้รอชำระแล้ว จึงยืนยันไม่ได้',
        review_not_matched: 'เงินรายการนี้ไม่ได้รอตรวจสอบแล้ว หรือไม่ใช่ของบิลนี้ กรุณาโหลดหน้านี้ใหม่',
        review_not_confirmable: 'ใช้เงินรายการนี้ยืนยันบิลไม่ได้ กรุณาคืนเงินหรือแก้ไขก่อน แล้วบันทึกผลการตรวจสอบ',
        amount_not_confirmed: 'กรุณายืนยันว่าฝ่ายการเงินตรวจสอบยอดเงินและแพ็กเกจเดิมแล้ว',
        not_under_review: 'เงินรายการนี้ไม่ได้รอการตรวจสอบ',
        invalid_decision: 'กรุณาเลือกผลการตรวจสอบ และใส่เลขอ้างอิงหรือหมายเหตุสั้น ๆ',
      },
      cycles: { Monthly: 'รายเดือน', Yearly: 'รายปี' },
      decisions: {
        refunded: 'คืนเงินแล้ว',
        duplicate_refunded: 'จ่ายซ้ำ และคืนเงินแล้ว',
        recorded_manually: 'บันทึกรับเงินเองแล้ว',
        no_action_needed: 'ตรวจสอบแล้ว ไม่ต้องทำอะไรเพิ่ม',
      },
      colBill: 'เลขอ้างอิงและรหัสบิล',
      billId: 'รหัสบิล',
      billReference: 'เลขอ้างอิงของบิล',
      openReviewBadge: 'มีเงินรอตรวจสอบ',
      openReviewWarning: 'บิลนี้มีเงินจาก Omise ที่รอตรวจสอบอยู่ ถ้าลูกค้าจ่ายด้วยเงินรายการนั้น ให้กดยกเลิก แล้วยืนยันจากรายการรอตรวจสอบแทน ถ้ายืนยันที่นี่ เงินรายการนั้นจะยังรอตรวจสอบต่อไป',
      cancelBtn: 'ยกเลิก',
      confirmOutsideTitle: 'ยืนยันเงินที่ได้รับนอก Omise',
      confirmOutsideNote: 'ใช้เมื่อได้รับเงินโอนหรือเงินช่องทางอื่นนอก Omise เท่านั้น',
      confirmReviewBtn: 'ยืนยันบิลนี้ด้วยเงินรายการนี้',
      confirmReviewTitle: 'ยืนยันบิลด้วยเงินที่รอตรวจสอบ',
      confirmReviewNote: 'ตรวจสอบรายการนี้ใน Omise ก่อนยืนยัน ระบบจะปิดเฉพาะเงินรายการนี้',
      confirmPeriodNote: 'ระบบจะเพิ่ม 1 รอบบิลต่อจากเวลาที่เหลืออยู่ กรุณาตรวจสอบวันหมดอายุก่อนยืนยัน',
      currentEndDate: 'วันหมดอายุปัจจุบัน',
      confirmedNotice: 'ยืนยันการชำระเงินแล้ว องค์กรใช้งานได้ถึง {date}',
      unchangedNotice: 'รายการนี้ดำเนินการไปแล้ว จึงไม่มีอะไรเปลี่ยนแปลง',
      amountReceived: 'ยอดที่ได้รับ',
      amountExpected: 'ยอดที่เรียกเก็บเดิม',
      amountNotKnown: 'ไม่ทราบ',
      amountConfirmedLabel: 'ฝ่ายการเงินตรวจสอบยอดเงินและแพ็กเกจเดิมแล้ว และตรงกับบิลนี้',
      reviewColFor: 'ชำระสำหรับ',
      reviewLoadFailed: 'โหลดรายการเงินรอตรวจสอบไม่สำเร็จ กรุณาโหลดหน้านี้ใหม่',
      purposeBill: 'บิลแพ็กเกจ',
      purposeDocument: 'เอกสาร',
      notFound: 'ไม่พบข้อมูล',
      resolveBtn: 'บันทึกผลการตรวจสอบ',
      resolveTitle: 'บันทึกผลการตรวจสอบของฝ่ายการเงิน',
      resolveNote: 'ขั้นตอนนี้ไม่ได้คืนเงินหรือบันทึกรับเงิน กรุณาคืนเงินหรือบันทึกรับเงินให้เสร็จก่อน เมื่อบันทึกแล้วจะแก้ไขไม่ได้ ถ้าไม่มีเงินของเอกสารที่รอตรวจสอบเหลืออยู่ และเอกสารยังไม่ได้ชำระ ลูกค้าจะชำระออนไลน์ได้อีก',
      resolveSubmitBtn: 'บันทึกผล',
      resolvedNotice: 'บันทึกผลการตรวจสอบแล้ว',
      decisionLabel: 'ผลการตรวจสอบ',
      decisionPlaceholder: 'เลือกผลการตรวจสอบ',
      referenceLabel: 'เลขอ้างอิงหรือหมายเหตุ',
      referenceHint: 'ไม่เกิน 200 ตัวอักษร ห้ามใส่รหัสผ่าน ข้อมูลบัตร หรือข้อมูลส่วนตัว ผู้ดูแลขององค์กรเห็นข้อความนี้ในบันทึกการใช้งานได้',
      previousPage: 'ก่อนหน้า',
      nextPage: 'ถัดไป',
      reviewTitle: 'เงินที่ได้รับแล้วแต่ยังไม่ได้บันทึก',
      reviewSubtitle: 'ตรวจสอบแต่ละรายการใน Omise ก่อน แล้วใช้เงินนั้นยืนยันบิล หรือคืนเงิน/บันทึกรับเงินให้เสร็จแล้วจึงบันทึกผลการตรวจสอบ (รายการเก่าสุดอยู่บนสุด)',
      reviewColReference: 'รหัส Omise',
      reviewColReason: 'สาเหตุ',
      reviewColDate: 'วันที่ได้รับ',
      reviewReasons: {
        not_pending: 'บิลนี้ไม่ได้รอชำระแล้ว',
        amount_unknown: 'ไม่ทราบยอดที่เรียกเก็บเดิม',
        amount_mismatch: 'ยอดเงินหรือสกุลเงินไม่ตรง',
        refunded: 'มีการคืนเงินใน Omise แล้ว',
        tenant_blocked: 'องค์กรถูกระงับหรือปิดใช้งาน',
        managed_by_platform: 'แพ็กเกจจัดการบนระบบกลางแล้ว กรุณาบันทึกเงินรายการนี้บนระบบกลางหรือคืนเงิน',
        charge_id_not_unique: 'พบรหัส Omise นี้มากกว่าหนึ่งรายการ',
        document_missing: 'ไม่พบเอกสาร',
        document_already_paid: 'เอกสารชำระแล้วด้วยวิธีอื่น',
        document_cancelled: 'เอกสารถูกยกเลิกหรือเป็นร่าง',
        document_changed: 'ยอดเอกสารเปลี่ยนไปแล้ว',
        accounting_period_locked: 'งวดบัญชีปิดแล้ว',
      },
      loading: 'กำลังโหลดข้อมูลบิล...',
      empty: 'ไม่พบรายการบิลค่าบริการ',
    },
    announcements: {
      title: 'ประกาศส่วนกลาง (Platform Announcements)',
      subtitle: 'ส่งแถบแจ้งเตือนถึงผู้ใช้งาน SME ทุกองค์กร เช่น กำหนดการปิดปรับปรุงระบบ หรืออัปเดตฟีเจอร์ใหม่',
      createBtn: 'สร้างประกาศใหม่',
      loading: 'กำลังโหลดประกาศ...',
      empty: 'ยังไม่มีประกาศในระบบ',
      statusActive: 'กำลังแสดงผล',
      statusClosed: 'ปิดการแสดงผล',
      createdAtPrefix: 'สร้างเมื่อ',
      startsAtPrefix: 'เริ่ม',
      endsAtPrefix: 'สิ้นสุด',
      editTitle: 'แก้ไข',
      deleteTitle: 'ลบ',
      modalEditTitle: 'แก้ไขประกาศส่วนกลาง',
      modalCreateTitle: 'สร้างประกาศส่วนกลาง',
      titleLabel: 'หัวข้อประกาศ *',
      messageLabel: 'รายละเอียดข้อความ *',
      severityLabel: 'ระดับความสำคัญ',
      severityInfo: 'Info (ข้อมูลทั่วไป)',
      severityWarning: 'Warning (แจ้งเตือนสำคัญ)',
      severityCritical: 'Critical (เร่งด่วน/ปิดปรับปรุง)',
      activeCheckboxLabel: 'เปิดแสดงผลประกาศนี้ทันที',
      startsAtLabel: 'วันที่เริ่มแสดง (ถ้ามี)',
      endsAtLabel: 'วันที่สิ้นสุด (ถ้ามี)',
      cancelBtn: 'ยกเลิก',
      savingBtn: 'กำลังบันทึก...',
      saveBtn: 'บันทึกประกาศ',
      sourcePlatformBadge: 'จาก Senic Tenants Platform',
      platformReadOnlyNote: 'ประกาศนี้ส่งมาจาก Platform จึงดูได้อย่างเดียว แก้ไขหรือถอนประกาศได้ที่ Senic Tenants Platform เท่านั้น',
      versionLabel: (version) => `เวอร์ชัน ${version}`,
      audienceEveryone: 'ผู้รับ: ทุกองค์กร',
      audiencePlans: (codes) => `แพ็กเกจ: ${codes}`,
      audienceTenants: (count) => `ระบุองค์กร ${count} แห่ง`,
    },
  },
  en: {
    login: {
      subtitle: 'Sign in to the Multi-Tenant SaaS Platform Portal',
      usernameLabel: 'Username (Admin)',
      passwordLabel: 'Password',
      signingIn: 'Signing in...',
      signInBtn: 'Sign In',
      demoSignInBtn: 'Quick Sign In (Demo Super Admin)',
      onlyPlatformAdmin: 'This account does not have Platform Super Admin privileges',
      invalidResponse: 'Invalid login response',
      loginFailed: 'Unable to sign in. Please verify your username and password',
      demoFailed: 'Unable to sign in to Demo account',
    },
    nav: {
      dashboard: 'Overview (Dashboard)',
      tenants: 'Organizations (Tenants)',
      packages: 'Pricing Plans (Packages)',
      invoices: 'SaaS Billing Invoices',
      announcements: 'Platform Announcements',
      logout: 'Sign Out',
      switchLocaleLabel: 'Switch Language / เปลี่ยนภาษา',
      openMenuAria: 'Open navigation menu',
      closeMenuAria: 'Close navigation menu',
      offlineBanner: 'Offline — No internet connection detected. Please check your network.',
    },
    dashboard: {
      loading: 'Loading data...',
      title: 'Platform Dashboard',
      totalTenantsLabel: 'Total Organizations (Tenants)',
      activeTenantsChange: (count) => `${count} active tenants`,
      totalUsersLabel: 'Total Platform Users',
      totalUsersChange: 'Across all tenants',
      mrrLabel: 'Monthly Recurring Revenue (MRR)',
      mrrChange: 'From active subscriptions',
      mrrOnPlatform: 'See the platform for income',
      systemStatusLabel: 'System Status',
      recentTxTitle: 'Recent SaaS Subscriptions',
      colTenant: 'Organization (Tenant)',
      colPlan: 'Plan',
      colPeriod: 'Start - End Date',
      colAmount: 'Amount (THB)',
      colStatus: 'Status',
      noRecentTx: 'No recent subscription records',
    },
    tenants: {
      title: 'Organizations (Tenants)',
      searchPlaceholder: 'Search company name or email...',
      colOrg: 'Company Name',
      colPlan: 'Current Plan',
      colUsage: 'Quota Usage (This Month)',
      colStatus: 'Status',
      colManage: 'Actions',
      selectPlanLabel: 'Select Plan',
      usersShort: 'Users',
      docsShort: 'Docs this month',
      unlimited: 'Unlimited',
      impersonateBtn: 'View as Tenant',
      impersonatingBtn: 'Generating...',
      impersonateMissingToken: 'Unable to issue tenant impersonation token',
      impersonateCopiedNotice: (name) => `Generated and copied impersonation link for ${name} (popup blocked)`,
      impersonateOpenedNotice: (name) => `Opened impersonation window for ${name} (Audit Log recorded)`,
      impersonateFailedNotice: (name) => `Failed to impersonate ${name}`,
      suspendBtn: 'Suspend Tenant',
      activateBtn: 'Activate Tenant',
      loading: 'Loading tenants...',
      empty: 'No tenants found',
      createBtn: 'Add Tenant',
      createModalTitle: 'Provision New Tenant Organization',
      companyNameLabel: 'Company / Organization Name *',
      taxIdLabel: 'Tax ID',
      emailLabel: 'Contact Email',
      phoneLabel: 'Phone',
      addressLabel: 'Registered Address',
      adminUsernameLabel: 'Admin Username *',
      adminPasswordLabel: 'Initial Password *',
      adminDisplayNameLabel: 'Admin Display Name',
      planLabel: 'Initial Subscription Plan',
      createSubmitBtn: 'Create Organization',
      creatingBtn: 'Creating...',
      cancelBtn: 'Cancel',
      createSuccessNotice: (name) => `Provisioned "${name}" with default warehouse & chart of accounts.`,
      createFailedNotice: 'Failed to create tenant organization. Please check the fields and try again.',
      changeFailedNotice: 'The change was not saved. Please try again.',
      managedNotice: 'Organizations, plans and statuses are managed on the platform. This page shows what the platform allows each organization now, and it can only be viewed.',
      noEntitlement: 'No entitlement received',
      endedStatus: (status) => `${status} (time has run out)`,
    },
    duplicates: {
      title: (count) => `${count} user name(s) used by more than one account`,
      help: 'These accounts are from before user names had to be unique. They can still sign in if their passwords differ, but the shared name cannot be used to get a password reset link. Agree each change with the organizations first. Nothing is renamed automatically: an administrator of the organization changes the user name on its user management page (section 4 of the access release guide).',
      truncated: 'Only part of the list is shown. Use the query in the operator guide to see all of it.',
      active: 'active',
      inactive: 'inactive',
      lastLogin: (date) => `last sign-in ${date}`,
      failed: 'Shared user names could not be checked. Please reload this page.',
    },
    packages: {
      managedNotice: 'The plans on this page have no effect on organizations that the platform manages. Manage their plans on the platform.',
      title: 'Subscription Plans',
      subtitle: 'Manage subscription pricing tiers and monthly quota limits',
      createBtn: 'Add New Plan',
      perMonth: '/month',
      yearlyLine: (price) => `or ฿${price}/year`,
      maxUsersLabel: 'Max Users',
      maxDocsLabel: 'Monthly Document Quota',
      unlimited: 'Unlimited',
      usersSuffix: 'seats',
      docsSuffix: 'docs',
      editBtn: 'Edit Plan',
      empty: 'No subscription plans found',
      modalEditTitle: 'Edit Plan',
      modalCreateTitle: 'Add New Plan',
      planNameLabel: 'Plan Name *',
      monthlyPriceLabel: 'Monthly Price (THB)',
      yearlyPriceLabel: 'Yearly Price (THB)',
      maxUsersInputLabel: 'Max Users (-1 = Unlimited)',
      maxDocsInputLabel: 'Monthly Document Quota (-1 = Unlimited)',
      featuresInputLabel: 'Features (JSON Array)',
      activeCheckboxLabel: 'Enable this plan (Active)',
      cancelBtn: 'Cancel',
      savingBtn: 'Saving...',
      saveBtn: 'Save Plan',
      saveFailed: 'Failed to save subscription plan',
    },
    invoices: {
      title: 'SaaS Billing Invoices',
      subtitle: 'Review subscription billing history and confirm tenant payments',
      filteredTotalLabel: 'Total on This Page (Current Prices)',
      searchPlaceholder: 'Search company, plan, bill id, charge id or bank reference...',
      filterAria: 'Filter invoice status',
      filterAll: 'All Statuses',
      colTenant: 'Organization (Tenant)',
      colPlan: 'Plan',
      colAmount: 'Current Plan Price',
      colPeriod: 'Billing Period',
      colStatus: 'Status',
      colManage: 'Actions',
      confirmPaidBtn: 'Confirm Payment',
      updatingBtn: 'Saving...',
      paidDone: 'Paid',
      managedBill: 'Managed on the platform',
      markPaidFailed: 'Failed to update payment status',
      errors: {
        tenant_managed_by_platform: 'The platform manages this organization\'s plan, so this bill cannot be confirmed here. Record the payment on the platform, or refund it.',
        tenant_blocked: 'This organization is suspended or inactive. Activate it before you confirm the payment.',
        not_pending: 'This bill is no longer waiting for payment, so it cannot be confirmed.',
        review_not_matched: 'This payment is no longer under review, or it belongs to another bill. Reload this page.',
        review_not_confirmable: 'This payment cannot confirm a bill. Refund or correct it first, then record the decision.',
        amount_not_confirmed: 'Confirm that Finance has checked the original amount and plan.',
        not_under_review: 'This payment is not under review.',
        invalid_decision: 'Choose a decision and enter a short reference or note.',
      },
      cycles: { Monthly: 'Monthly', Yearly: 'Yearly' },
      decisions: {
        refunded: 'Refunded',
        duplicate_refunded: 'Paid twice, and refunded',
        recorded_manually: 'Recorded by hand',
        no_action_needed: 'Checked, nothing more to do',
      },
      colBill: 'Reference and Bill ID',
      billId: 'Bill ID',
      billReference: 'Bill reference',
      openReviewBadge: 'Has a payment under review',
      openReviewWarning: 'This bill has an Omise payment under review. If that payment is for this bill, cancel and confirm it from the review list instead. If you confirm here, that payment stays under review.',
      cancelBtn: 'Cancel',
      confirmOutsideTitle: 'Confirm Money Received Outside Omise',
      confirmOutsideNote: 'Use this only for a bank transfer, or other money received outside Omise.',
      confirmReviewBtn: 'Confirm this bill with this payment',
      confirmReviewTitle: 'Confirm a Bill with a Payment Under Review',
      confirmReviewNote: 'Check this charge in Omise first. Only this payment is resolved.',
      confirmPeriodNote: 'One billing period is added after any time that is left. Check the end date first.',
      currentEndDate: 'Current end date',
      confirmedNotice: 'Payment confirmed. The organization is now valid until {date}.',
      unchangedNotice: 'This was already done, so nothing changed.',
      amountReceived: 'Amount received',
      amountExpected: 'Original charge',
      amountNotKnown: 'Not known',
      amountConfirmedLabel: 'Finance has checked the original amount and plan, and they match this bill.',
      reviewColFor: 'Payment For',
      reviewLoadFailed: 'The payments under review could not be loaded. Reload this page.',
      purposeBill: 'Plan bill',
      purposeDocument: 'Document',
      notFound: 'Not found',
      resolveBtn: 'Resolve',
      resolveTitle: "Record Finance's Decision",
      resolveNote: 'This does not refund or record any money. Refund the payment, or record it by hand, first. A decision cannot be changed. If no payment for a document is left under review and the document is still unpaid, the customer can pay it online again.',
      resolveSubmitBtn: 'Save decision',
      resolvedNotice: 'The decision was saved.',
      decisionLabel: 'Decision',
      decisionPlaceholder: 'Choose a decision',
      referenceLabel: 'Reference or note',
      referenceHint: "Up to 200 characters. Do not enter passwords, card data or private details. The organization's administrators can see this in their audit log.",
      previousPage: 'Previous',
      nextPage: 'Next',
      reviewTitle: 'Payments Received but Not Applied',
      reviewSubtitle: 'First check each charge in Omise. Then use it to confirm its bill, or refund it or record it by hand and resolve it. The oldest is first.',
      reviewColReference: 'Omise Charge',
      reviewColReason: 'Reason',
      reviewColDate: 'Received',
      reviewReasons: {
        not_pending: 'The bill was no longer waiting for payment',
        amount_unknown: 'The original charged amount is not known',
        amount_mismatch: 'The amount or currency does not match',
        refunded: 'Already refunded in Omise',
        tenant_blocked: 'The organization is suspended or inactive',
        managed_by_platform: 'The platform now manages the plan. Record this payment there, or refund it',
        charge_id_not_unique: 'More than one record has this Omise charge',
        document_missing: 'The document was not found',
        document_already_paid: 'The document was already paid another way',
        document_cancelled: 'The document is cancelled or a draft',
        document_changed: 'The document total has changed',
        accounting_period_locked: 'The accounting period is closed',
      },
      loading: 'Loading billing invoices...',
      empty: 'No billing invoices found',
    },
    announcements: {
      title: 'Platform Announcements',
      subtitle: 'Broadcast system-wide alert banners to all SME tenants',
      createBtn: 'New Announcement',
      loading: 'Loading announcements...',
      empty: 'No announcements found',
      statusActive: 'Active',
      statusClosed: 'Inactive',
      createdAtPrefix: 'Created',
      startsAtPrefix: 'Starts',
      endsAtPrefix: 'Ends',
      editTitle: 'Edit',
      deleteTitle: 'Delete',
      modalEditTitle: 'Edit Platform Announcement',
      modalCreateTitle: 'Create Platform Announcement',
      titleLabel: 'Announcement Title *',
      messageLabel: 'Announcement Message *',
      severityLabel: 'Severity Level',
      severityInfo: 'Info (General Information)',
      severityWarning: 'Warning (Important Notice)',
      severityCritical: 'Critical (Urgent / Maintenance)',
      activeCheckboxLabel: 'Publish this announcement immediately',
      startsAtLabel: 'Start Date (Optional)',
      endsAtLabel: 'End Date (Optional)',
      cancelBtn: 'Cancel',
      savingBtn: 'Saving...',
      saveBtn: 'Save Announcement',
      sourcePlatformBadge: 'From Senic Tenants Platform',
      platformReadOnlyNote: 'Sent by the platform, so it is read-only here. Edit or withdraw it in Senic Tenants Platform.',
      versionLabel: (version) => `Version ${version}`,
      audienceEveryone: 'Audience: every tenant',
      audiencePlans: (codes) => `Plans: ${codes}`,
      audienceTenants: (count) => (count === 1 ? '1 named tenant' : `${count} named tenants`),
    },
  },
};

interface AdminLocaleContextValue {
  locale: AdminLocale;
  setLocale: (locale: AdminLocale) => void;
  toggleLocale: () => void;
  t: AdminTranslations;
}

const STORAGE_KEY = 'sa_locale';

const AdminLocaleContext = createContext<AdminLocaleContextValue | undefined>(undefined);

export function AdminLocaleProvider({ children }: { children: ReactNode }) {
  const [locale, setLocaleState] = useState<AdminLocale>(() => {
    const saved = localStorage.getItem(STORAGE_KEY);
    return saved === 'en' || saved === 'th' ? saved : 'th';
  });

  useEffect(() => {
    localStorage.setItem(STORAGE_KEY, locale);
    document.documentElement.lang = locale;
  }, [locale]);

  const setLocale = (next: AdminLocale) => setLocaleState(next);
  const toggleLocale = () => setLocaleState((prev) => (prev === 'th' ? 'en' : 'th'));

  return (
    <AdminLocaleContext.Provider
      value={{
        locale,
        setLocale,
        toggleLocale,
        t: ADMIN_RESOURCES[locale],
      }}
    >
      {children}
    </AdminLocaleContext.Provider>
  );
}

// eslint-disable-next-line react-refresh/only-export-components
export function useAdminLocale() {
  const ctx = useContext(AdminLocaleContext);
  if (!ctx) {
    return {
      locale: 'th' as AdminLocale,
      setLocale: () => {},
      toggleLocale: () => {},
      t: ADMIN_RESOURCES.th,
    };
  }
  return ctx;
}
