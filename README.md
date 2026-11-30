# MacroSuite

ตัวควบคุมมาโครหน้าจอ/อินพุตสำหรับ Windows 10 2004+ (build 19041 ขึ้นไป) x64

## สถาปัตยกรรม

| ชั้น | บทบาท |
|---|---|
| CaptureOrchestrator | ศูนย์ควบคุม: DmoDiag+DwmCap เป็น preflight; ต้องทดสอบ WGC session/frame จริงก่อนระบุว่า Verified; GDI เป็น fallback แบบมีเงื่อนไข |
| WindowsCaptureProvider | Windows Graphics Capture (D3D11 + BGRA) |
| GdiBitBltProvider | BitBlt + PrintWindow(PW_RENDERFULLCONTENT) |
| DmoDiag / DwmCap | probe ความพร้อมของ graphics stack และสถานะ composition |
| SharedFrameProducer/Reader | ท่อเฟรมผ่าน named shared memory protocol v2 (named mutex + 3 slots) |
| ForegroundInputTest | วัดว่าเส้นทางอินพุตไปถึงเป้าได้จริงและ latency เท่าไร |
| NativeInjector + HookDll | ฉีด DLL และ hook GetAsyncKeyState ในเป้า ส่งสัญญาณกลับผ่าน named pipe |
| MainWindow | UI ศูนย์กลาง |

## Build

ต้องมี: .NET 8 SDK, VS 2022 + MSVC x64 (Desktop C++), Windows SDK 10.0.19041+

    dotnet build MacroSuite.sln -c Release -p:Platform=x64

หรือ    powershell -ExecutionPolicy Bypass -File publish.ps1

## กติกาการใช้งาน

1. รันแบบ Administrator (manifest บังคับ)
2. เลือกเป้า -> ตรวจความพร้อม -> ต้องไม่มี Blocker ก่อนจับภาพ
3. ถ้า verdict เป็น Degraded/Unsupported orchestrator จะเลือก GDI เองและแจ้งใน Status
4. Hotkey: Ctrl+Alt+F9 บันทึก/หยุด, F10 เล่น, F11 หยุดเล่น