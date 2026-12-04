from pathlib import Path
import pefile,struct,re
def extract(f):
 b=f.read_bytes();pe=pefile.PE(data=b);base=pe.OPTIONAL_HEADER.ImageBase;width=8 if pe.OPTIONAL_HEADER.Magic==0x20b else 4;fmt='Q' if width==8 else 'I'
 def cstr(v):
  off=pe.get_offset_from_rva(v-base);end=b.index(b'\0',off);return b[off:end].decode('ascii')
 def position(name):
  off=b.index(name+b'\0');va=base+pe.get_rva_from_offset(off);hits=list(re.finditer(re.escape(struct.pack('<'+fmt,va)),b));assert len(hits)==1;return hits[0].start()-width
 start=position(b'Am29F002(N)BB');stride=position(b'Am29F002(N)BT')-start;print(f,'layout',width,hex(start),stride)
 result=[]
 for i,off in enumerate(range(start,len(b)-stride,stride)):
  vendor,name=struct.unpack_from('<'+fmt*2,b,off);x=off+width*2
  if not vendor and not name:break
  bus,mid,did,size,page,features,*tested=struct.unpack_from('<11I',b,x);cmd,probe,timing=struct.unpack_from('<IIi',b,x+44);erasers=[]
  for j in range(8):
   regions=[{'sizeBytes':s,'count':n} for s,n in struct.iter_unpack('<II',b[x+56+j*44:x+96+j*44]) if s or n];fn=struct.unpack_from('<I',b,x+96+j*44)[0];erasers.append({'regions':regions,'function':fn})
  printlock,unlock,write,read=struct.unpack_from('<4I',b,x+408);vmin,vmax=struct.unpack_from('<HH',b,x+424);gran=struct.unpack_from('<I',b,x+428)[0]
  # shortcut: retain trailing ABI words verbatim; decode their fields after reviewing this build's ABI.
  extension=list(struct.unpack_from('<41I',b,x+432))
  assert bus in range(1,32) and size>=0 and all(t in range(5) for t in tested) and 0<=vmin<=vmax<=6000,(i,hex(off),vmin,vmax)
  result.append({'manufacturer':cstr(vendor),'model':cstr(name),'family':{1:'PARALLEL',2:'LPC',4:'FWH',8:'SPI',16:'PROG'}.get(bus,str(bus)),'parameters':{'busMask':bus,'manufacturerId':mid,'modelId':did,'capacityBytes':size*1024,'pageBytes':page,'featureBits':features,'tested':dict(zip(['probe','read','erase','write','writeProtect'],tested)),'spiCommandSet':cmd,'probeFunction':probe,'probeTimingUs':timing,'blockErasers':erasers,'printLockFunction':printlock,'unlockFunction':unlock,'writeFunction':write,'readFunction':read,'voltageMv':{'min':vmin,'max':vmax},'writeGranularity':gran,'extensionWords':extension}})
 assert not vendor and not name,'missing table terminator'
 print('records',len(result),'generic',sum(c['parameters']['modelId']==0xffff for c in result))
 return result
