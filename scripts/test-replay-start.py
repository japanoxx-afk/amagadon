"""Emulate the Format 4 replay start runtime on the shipped HD executable.

Usage: test-replay-start.py <Armageddon.HD-preview.exe>
The launcher round trip (0x2335000) and the CRT per-thread lookup are replaced
by recorders; every other instruction is the generated code or the game's own.
This checks control flow and register preservation. It is not a game run.
"""
import re,struct,sys,hashlib
from pathlib import Path
ROOT=Path(__file__).resolve().parent.parent;sys.path.insert(0,str(ROOT/'.tools'))
import pefile
from unicorn import Uc,UC_ARCH_X86,UC_MODE_32,UC_HOOK_CODE
from unicorn.x86_const import *
exe=Path(sys.argv[1]);raw=exe.read_bytes()
assert hashlib.sha256(raw).hexdigest()=='1a3051c992ea27f3b10545f6623642c2071d31070ae54d5e98129f99c9cb6c22','HD patch output expected'
source=(ROOT/'src'/'ReplayStart.cs').read_text(encoding='utf-8')
code=bytes.fromhex(re.search(r'Code="([0-9a-f]+)"',source).group(1))
sites=[(int(a,16),bytes.fromhex(b),bytes.fromhex(c)) for a,b,c in re.findall(r'new\[\]\{"([0-9a-f]+)","([0-9a-f]+)","([0-9a-f]+)"\}',source)]
BASE=int(re.search(r'Address=0x([0-9a-f]+)',source).group(1),16)
BOX,SYNC,STATE,MULTI,PTD=0x233a000,0x2335000,0x504f48,0x513ed4,0x3000000
image=pefile.PE(data=raw).get_memory_mapped_image()
REGS=[UC_X86_REG_EAX,UC_X86_REG_EBX,UC_X86_REG_ECX,UC_X86_REG_EDX,UC_X86_REG_ESI,UC_X86_REG_EDI,UC_X86_REG_EBP,UC_X86_REG_ESP]

def machine():
    u=Uc(UC_ARCH_X86,UC_MODE_32);u.mem_map(0x400000,0x2000000);u.mem_write(0x400000,image)
    u.mem_map(PTD,0x10000);u.mem_map(0x4000000,0x20000)
    assert not any(u.mem_read(BASE,len(code)+16)),'code space must be unused in the shipped patch'
    assert not any(u.mem_read(BOX+0x30,16)),'mailbox slots must be unused'
    for address,before,after in sites:
        assert bytes(u.mem_read(address,len(before)))==before,hex(address)
        u.mem_write(address,after)
    u.mem_write(BASE,code);return u
def get(u,a):return struct.unpack('<I',u.mem_read(a,4))[0]
def put(u,a,v):u.mem_write(a,struct.pack('<I',v&0xffffffff))

def frame(u,state,on_sync=None):
    """Run one main-loop pass through the hooked site; return sync kinds."""
    kinds=[];u.mem_write(STATE,bytes([state]))
    sp=0x4010000;u.reg_write(UC_X86_REG_ESP,sp);put(u,sp+0x14,0x11223344)
    values=[0xa1a1a1a1,0xb2b2b2b2,0xc3c3c3c3,0xd4d4d4d4,0xe5e5e5e5,0xf6f6f6f6,0x07070707]
    for r,v in zip(REGS,values):u.reg_write(r,v)
    u.reg_write(UC_X86_REG_EFLAGS,0x246|0x1)
    def hook(u,address,size,_):
        if address in(SYNC,0x4c2f13):
            if address==SYNC:
                kinds.append(u.reg_read(UC_X86_REG_EAX))
                if on_sync:on_sync(u,kinds[-1])
                # the shipped routine clobbers these
                for r in(UC_X86_REG_EAX,UC_X86_REG_EBX,UC_X86_REG_ECX,UC_X86_REG_EDX,UC_X86_REG_EDI):u.reg_write(r,0xdeadbeef)
            else:u.reg_write(UC_X86_REG_EAX,PTD)
            t=u.reg_read(UC_X86_REG_ESP);u.reg_write(UC_X86_REG_EIP,get(u,t));u.reg_write(UC_X86_REG_ESP,t+4)
    h=u.hook_add(UC_HOOK_CODE,hook);u.emu_start(0x4532c7,0x4532cc,count=2000);u.hook_del(h)
    assert u.reg_read(UC_X86_REG_EIP)==0x4532cc
    now=u.mem_read(STATE,1)[0]
    assert u.reg_read(UC_X86_REG_EAX)==(values[0]&0xffffff00|now),'AL must hold the state byte'
    for r,v in list(zip(REGS,values))[1:]:assert u.reg_read(r)==v,'register changed'
    assert u.reg_read(UC_X86_REG_ESP)==sp and u.reg_read(UC_X86_REG_EFLAGS)&0xcd5==0x246&0xcd5|1,'stack/flags changed'
    return kinds,now

def loader(u,on_sync=None):
    """The game's own state dispatch from 0x4533f7 into the loader block."""
    kinds=[];sp=0x4010000;u.reg_write(UC_X86_REG_ESP,sp)
    values=[0x11111111,0x22222222,0x33333333,0x44444444,0x55555555,0x66666666,0x77777777]
    for r,v in zip(REGS,values):u.reg_write(r,v)
    def hook(u,address,size,_):
        if address==SYNC:
            kinds.append(u.reg_read(UC_X86_REG_EAX))
            if on_sync:on_sync(u,kinds[-1])
            for r in(UC_X86_REG_EAX,UC_X86_REG_EBX,UC_X86_REG_ECX,UC_X86_REG_EDX,UC_X86_REG_EDI):u.reg_write(r,0xdeadbeef)
            t=u.reg_read(UC_X86_REG_ESP);u.reg_write(UC_X86_REG_EIP,get(u,t));u.reg_write(UC_X86_REG_ESP,t+4)
    put(u,0x572b58,0x0badf00d)
    h=u.hook_add(UC_HOOK_CODE,hook);u.emu_start(0x4533f7,0x45340a,count=2000);u.hook_del(h)
    assert u.reg_read(UC_X86_REG_EIP)==0x45340a and u.reg_read(UC_X86_REG_ECX)==0x0badf00d,'loader block must continue with its first instruction done'
    assert u.reg_read(UC_X86_REG_EAX)==0x11111103 and u.reg_read(UC_X86_REG_ESP)==sp
    for r,v in list(zip(REGS,values))[3:7]:assert u.reg_read(r)==v,'register changed'
    return kinds

def sequence(u,states,on_sync=None):
    """Main-loop passes. 'L' is a pass where the menu (state 2 block) starts a
    match: the game falls through into the loader in the same pass and the next
    pass is already state 4, exactly as the original loop does."""
    out=[]
    for s in states:
        if s=='L':
            kinds,now=frame(u,2,on_sync);out+=kinds
            if now==2:u.mem_write(STATE,b'\x03')      # menu handler set it after the hook
            out+=loader(u,on_sync)
        else:
            kinds,now=frame(u,s,on_sync);out+=kinds
            assert now!=3 or s==3,'only playback may enter the loader from the hook'
    return out
checks=0
# mode 0: inert
u=machine();assert sequence(u,[0,2,'L',4,4,2])==[];checks+=1
# recording: menu -> loader (same pass) -> game -> menu
u=machine();put(u,BOX,1)
assert sequence(u,[0,2,2,'L',4,4,4,2,2])==[13,14,1,1,1,4]
assert get(u,BOX+0x18)==0x11223344 and get(u,BOX+0x24)==0x4010010 and get(u,BOX+0x1c)==PTD+0x14
assert get(u,BOX+0x14)==0 and get(u,BOX+0x30)==0;checks+=1
# a second match in the same process records again
assert sequence(u,['L',4,2])==[13,14,1,4];checks+=1
# a state 3 byte seen by the frame hook itself is left alone
u=machine();put(u,BOX,1);assert sequence(u,[3])==[] and get(u,BOX+0x30)==0;checks+=1
# recording: state 4 reached without the loader (saved game loaded from the menu) is not recorded
u=machine();put(u,BOX,1);assert sequence(u,[2,4,4,2])==[];checks+=1
# recording: multiplayer untouched
u=machine();put(u,BOX,1);put(u,MULTI,1);assert sequence(u,[2,'L',4,4,2])==[] and get(u,BOX+0x30)==0;checks+=1
# recording: launcher timeout (shipped routine clears the mode) stops immediately
u=machine();put(u,BOX,1)
assert sequence(u,['L',4,4],lambda u,k:put(u,BOX,0) if k==14 else None)==[13,14];checks+=1
# playback: first menu frame enters the game's own loader once, without a recording round trip
u=machine();put(u,BOX,2)
kinds,now=frame(u,0);assert kinds==[] and now==0
kinds,now=frame(u,2);assert kinds==[12] and now==3 and get(u,BOX+0x10)==1 and get(u,BOX+0x30)==1
assert loader(u)==[]
assert sequence(u,[4,4,4])==[14,1,1,1]
assert sequence(u,[2,2])==[4] and u.mem_read(STATE,1)[0]==2,'must not restart after the match';checks+=1
# playback: launcher refused the setup (mode no longer 2) -> stay in the menu
u=machine();put(u,BOX,2)
kinds,now=frame(u,2,lambda u,k:put(u,BOX,0));assert kinds==[12] and now==2 and get(u,BOX+0x10)==0;checks+=1

def call_site(u,site,argument,until):
    sp=0x4010000;u.reg_write(UC_X86_REG_ESP,sp);put(u,sp,argument)
    def hook(u,address,size,_):
        if address==0x4c2f13:
            u.reg_write(UC_X86_REG_EAX,PTD);t=u.reg_read(UC_X86_REG_ESP);u.reg_write(UC_X86_REG_EIP,get(u,t));u.reg_write(UC_X86_REG_ESP,t+4)
    h=u.hook_add(UC_HOOK_CODE,hook);u.emu_start(site,until,count=200);u.hook_del(h)
    assert u.reg_read(UC_X86_REG_EIP)==until and u.reg_read(UC_X86_REG_ESP)==sp
ENGINE,CRT=0x402a6d,0x4774e7
for mode,flags,stored,argument,expected,kept in [(0,0,0,37,37,0),(1,0,0,37,37,37),(2,1,91,37,91,91),(2,0,91,37,37,91),(3,1,91,37,37,91)]:
    u=machine();put(u,BOX,mode);put(u,BOX+0x3c,flags);put(u,BOX+0x34,stored)
    call_site(u,ENGINE,argument,ENGINE+5)
    assert u.mem_read(0x581158,1)[0]==expected and get(u,BOX+0x34)==kept and get(u,BOX+0x3c)==(1 if mode==1 else flags);checks+=1
for mode,flags,stored,argument,expected,kept in [(0,0,0,1234567,1234567,0),(1,0,0,1234567,1234567,1234567),(2,2,7654321,1234567,7654321,7654321),(2,1,7654321,1234567,1234567,7654321)]:
    u=machine();put(u,BOX,mode);put(u,BOX+0x3c,flags);put(u,BOX+0x38,stored)
    call_site(u,CRT,argument,CRT+5)
    assert get(u,PTD+0x14)==expected and get(u,BOX+0x38)==kept and get(u,BOX+0x3c)==(2 if mode==1 else flags);checks+=1
# the game's own skirmish seed code (GetTickCount -> % 100 -> 0x4a3c90), recorded then forced
STUB=0x4000100
def skirmish(mode,flags,stored,tick):
    u=machine();put(u,BOX,mode);put(u,BOX+0x3c,flags);put(u,BOX+0x34,stored)
    put(u,0x4cb1a8,STUB);u.mem_write(STUB,b'\xb8'+struct.pack('<I',tick)+b'\xc3')
    u.reg_write(UC_X86_REG_ESP,0x4010000);u.emu_start(0x402a5c,0x402a75,count=300)
    assert u.reg_read(UC_X86_REG_EIP)==0x402a75
    return u.mem_read(0x581158,1)[0],get(u,BOX+0x34)
index,kept=skirmish(1,0,0,123456);assert index==kept==(123456+1)%100
assert skirmish(2,1,kept,999)==(kept,kept);checks+=2
print('replay start runtime: %d checks passed'%checks)

# --- setup sufficiency for the original player setup (0x402740) -------------
# Record side: random lobby slots and a random tick. Playback side: a new image
# with different leftovers and a different tick, plus only what the launcher
# writes (ReplaySetup.Ranges and the seeds). The original function must build
# the same players. Skirmish branch; sprintf is the only replaced call.
import random
setup_source=(ROOT/'src'/'ReplaySetup.cs').read_text(encoding='utf-8')
symbols={'Slots':0x513c60,'MapPath':0x507930,'Music':0x504b68}
ranges=[(symbols[a] if a in symbols else int(a,16),int(b,0)) for a,b in re.findall(r'new\[\]\{(Slots|MapPath|Music|0x[0-9a-f]+),(0x[0-9a-f]+|\d+)\}',setup_source)]
assert len(ranges)==6 and ranges[0]==(0x513c60,0x280),ranges
MANAGER=0x3100000
OUTPUTS=[(MANAGER+0x7108,1),(MANAGER+0x7134,0x24),(MANAGER+0x912c,0x24),(MANAGER+0x240f0,10),(MANAGER+0x25137,12),
         (0x513c60,0x280),(0x4e7270,1),(0x4f98f8,0x320),(0x4f9890,1),(0x503bc8,4),(0x502df8,4),(0x581158,1),(0x4f9da8,4)]
def player_setup(u,tick):
    put(u,0x504a10,MANAGER);put(u,0x4cb1a8,STUB);u.mem_write(STUB,b'\xb8'+struct.pack('<I',tick)+b'\xc3')
    put(u,0x502dfc,0x1111);put(u,0x502e00,0x2222);put(u,0x502e04,0x3333)
    sp=0x4010000;u.reg_write(UC_X86_REG_ESP,sp)
    def hook(u,address,size,_):
        if address==0x4bfa77:
            t=u.reg_read(UC_X86_REG_ESP);u.reg_write(UC_X86_REG_EIP,get(u,t));u.reg_write(UC_X86_REG_ESP,t+4)
    h=u.hook_add(UC_HOOK_CODE,hook);u.emu_start(0x402740,0x402c77,count=200000);u.hook_del(h)
    assert u.reg_read(UC_X86_REG_EIP)==0x402c77
    return [bytes(u.mem_read(a,n)) for a,n in OUTPUTS]
rng=random.Random(20261203);unseeded=0
for case in range(40):
    block=bytearray(rng.randbytes(0x280))
    struct.pack_into('<I',block,0x513ed4-0x513c60,0)                      # single player
    for n in range(1,9):
        block[0x513c63+n-0x513c60]=rng.choice([0,1,2,2])                  # slot kind, 2 = computer
        block[0x513cd3+(n-1)*0x3c-0x513c60]=rng.choice([5,6,7,8])         # race, 8 = random
        block[0x513cd4+(n-1)*0x3c-0x513c60]=rng.choice([9,10,11,12,0])    # team
        block[0x513ca0+(n-1)*0x3c-0x513c60+0x32]=0                        # name terminator
    block[0x513e8c-0x513c60+0x20]=0
    a=machine();a.mem_map(MANAGER,0x30000);put(a,BOX,1)
    a.mem_write(0x513c60,bytes(block));a.mem_write(0x504f72,b'\x01');a.mem_write(0x4e7270,bytes([rng.randrange(9)]))
    captured=[bytes(a.mem_read(x,n)) for x,n in ranges]
    expected=player_setup(a,rng.randrange(1<<32))
    flags,seed=get(a,BOX+0x3c),get(a,BOX+0x34);assert flags==1 and seed<100
    b=machine();b.mem_map(MANAGER,0x30000);put(b,BOX,2)
    b.mem_write(0x513c60,rng.randbytes(0x280));b.mem_write(0x4e7270,b'\x07')  # leftovers of another process
    for (x,n),data in zip(ranges,captured):b.mem_write(x,data)
    put(b,0x513ed4,0);put(b,BOX+0x34,seed);put(b,BOX+0x3c,flags)
    actual=player_setup(b,rng.randrange(1<<32))
    for (x,n),e,v in zip(OUTPUTS,expected,actual):assert e==v,'case %d: output 0x%x differs'%(case,x)
    # control: the same setup without the recorded seed and with another tick
    c=machine();c.mem_map(MANAGER,0x30000);put(c,BOX,2)
    for (x,n),data in zip(ranges,captured):c.mem_write(x,data)
    put(c,0x513ed4,0)
    unseeded+=player_setup(c,seed+50-1)!=expected
assert unseeded>10,'the control must show that the recorded seed matters'
print('replay start setup: 40 random lobby cases rebuilt identically by the original player setup; %d differ without the recorded seed'%unseeded)
