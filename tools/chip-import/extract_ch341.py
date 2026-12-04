from pathlib import Path
import ctypes as c,ctypes.wintypes as w,struct,time,json,sys,shutil,hashlib
import win32process,win32con,win32api
source=Path(sys.argv[1]);cache=Path(sys.argv[2]).resolve();p=cache/'ch341-runtime';p.mkdir(parents=True,exist_ok=True)
# shortcut: native call addresses are specific to this build; re-extract them for another executable.
assert hashlib.sha256((source/'CH341A.exe').read_bytes()).hexdigest()=='758fdfbee384a06050a12f9b96f6f7322c71b78aa45ec2002b9935184912eeba'
assert hashlib.sha256((source/'DataBase.Dat').read_bytes()).hexdigest()=='897390636adaa61011a196a64ce7ffa578bb3a0890a5d80f10621d6431075f08'
for f in source.iterdir():
 if f.is_file() and f.suffix.lower() in ['.exe','.dll','.dat','.ini']:shutil.copy2(f,p/f.name)
k=c.WinDLL('kernel32',use_last_error=True)
k.ReadProcessMemory.argtypes=[w.HANDLE,c.c_void_p,c.c_void_p,c.c_size_t,c.POINTER(c.c_size_t)];k.WriteProcessMemory.argtypes=k.ReadProcessMemory.argtypes
k.VirtualAllocEx.argtypes=[w.HANDLE,c.c_void_p,c.c_size_t,w.DWORD,w.DWORD];k.VirtualAllocEx.restype=c.c_void_p
k.CreateRemoteThread.argtypes=[w.HANDLE,c.c_void_p,c.c_size_t,c.c_void_p,c.c_void_p,w.DWORD,c.c_void_p];k.CreateRemoteThread.restype=w.HANDLE
k.WaitForSingleObject.argtypes=[w.HANDLE,w.DWORD];k.CloseHandle.argtypes=[w.HANDLE]
si=win32process.STARTUPINFO();si.dwFlags=win32con.STARTF_USESHOWWINDOW;si.wShowWindow=0
h,t,pid,tid=win32process.CreateProcess(str(p/'CH341A.exe'),None,None,None,False,0,None,str(p),si);hproc=h;h=int(hproc)
def read(a,n):
 b=c.create_string_buffer(n);r=c.c_size_t();assert k.ReadProcessMemory(h,a,b,n,c.byref(r)),(hex(a),c.get_last_error());return b.raw[:r.value]
def write(a,b):
 n=c.c_size_t();assert k.WriteProcessMemory(h,a,b,len(b),c.byref(n))
def u32(a):return struct.unpack('<I',read(a,4))[0]
def text(a):return read(a,u32(a-4)*2).decode('utf-16le') if a else ''
def run(code):
 write(codeptr,code);thread=k.CreateRemoteThread(h,None,0,codeptr,None,0,None);assert thread
 try:assert k.WaitForSingleObject(thread,60000)==0,'remote read timed out'
 finally:k.CloseHandle(thread)
class Code:
 def __init__(self):self.b=bytearray()
 def emit(self,b):self.b.extend(b)
 def imm(self,op,v):self.emit(op+struct.pack('<I',v))
 def call(self,addr):self.emit(b'\xe8'+struct.pack('<i',addr-(codeptr+len(self.b)+5)))
try:
 time.sleep(3);codeptr=k.VirtualAllocEx(h,None,0x10000,0x3000,0x40);out=k.VirtualAllocEx(h,None,0x2000000,0x3000,0x04);slot=codeptr+0xf000
 dm=u32(0x5bdf1c);ds=u32(dm+0x5c);print('DATASET',hex(ds))
 b=Code();b.emit(b'\x60');b.imm(b'\xa1',0x561c78);b.imm(b'\xba',1);b.emit(b'\x31\xc9');b.call(0x56f3b4);b.emit(b'\x89\xc3');b.imm(b'\xa3',out)
 b.emit(b'\x89\xd8');b.imm(b'\xba',u32(dm+0x58));b.call(0x56f110)
 b.emit(b'\x89\xd8');b.imm(b'\xba',0x5756f4);b.call(0x56e2cc)
 b.emit(b'\x89\xd8');b.imm(b'\xba',0x5784a8);b.call(0x56f524)
 b.emit(b'\x89\xd8');b.call(0x54e37c);b.emit(b'\x61\x31\xc0\xc2\x04\x00');run(bytes(b.b));ds=u32(out);write(out,bytes(8));print('CLONE',hex(ds))
 fields=u32(ds+0x30);lst=u32(fields+4);count=u32(lst+8);items=u32(lst+4);ptrs=struct.unpack('<'+'I'*count,read(items,count*4));names=[text(u32(f+0x38)) for f in ptrs];print('FIELDS',count,names)
 b=Code();b.emit(b'\x60');b.imm(b'\xbb',ds);b.imm(b'\xbf',out+8);loop=len(b.b)
 b.emit(b'\x80\xbb\xa1\x00\x00\x00\x00\x0f\x85');endjump=len(b.b);b.emit(bytes(4))
 for f in ptrs:
  b.imm(b'\xb8',f);b.imm(b'\xba',slot);b.emit(b'\x8b\x08\xff\x51\x64');b.imm(b'\x8b\x35',slot);b.emit(b'\x31\xc9\x85\xf6\x74\x03\x8b\x4e\xfc\x89\x0f\x83\xc7\x04\x01\xc9\xf3\xa4');b.imm(b'\xb8',slot);b.call(0x4060ec)
 b.imm(b'\x81\xff',out+0x1ff0000);b.emit(b'\x72\x02\x0f\x0b');b.imm(b'\xff\x05',out);b.emit(b'\x89\xd8');b.call(0x550c04);b.emit(b'\xe9'+struct.pack('<i',loop-(len(b.b)+5)))
 end=len(b.b);struct.pack_into('<i',b.b,endjump,end-(endjump+4));b.emit(b'\x89\xf8');b.imm(b'\x2d',out);b.imm(b'\xa3',out+4);b.emit(b'\x61\x31\xc0\xc2\x04\x00');run(bytes(b.b))
 n,size=struct.unpack('<II',read(out,8));assert size<0x2000000;data=read(out+8,size-8);rows=[];off=0
 for i in range(n):
  row={}
  for name in names:
   ln=struct.unpack_from('<I',data,off)[0];off+=4;row[name]=data[off:off+ln*2].decode('utf-16le');off+=ln*2
  rows.append(row)
 assert off==len(data) and read(ds+0xa1,1)==b'\x01';(cache/'ch341-chips.json').write_text(json.dumps(rows,ensure_ascii=False,indent=2),encoding='utf-8');print('EXTRACTED',n,size,rows[:1])
finally:
 win32api.TerminateProcess(h,0);hproc.Close();t.Close()


