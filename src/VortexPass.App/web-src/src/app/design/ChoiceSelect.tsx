import {Children,isValidElement,useEffect,useId,useLayoutEffect,useRef,useState,type ComponentProps,type KeyboardEvent} from 'react';
import {createPortal} from 'react-dom';
import {Icon} from './Icon';

type Option={value:string; label:string; disabled?:boolean};
type Props=Pick<ComponentProps<'select'>,'id'|'className'|'disabled'|'aria-label'|'children'> & {
  value:string;
  onValueChange:(value:string)=>void;
};

export default function ChoiceSelect({id,className,disabled,children,value,onValueChange,'aria-label':label}:Props){
  const options=Children.toArray(children).flatMap(child=>{
    if(!isValidElement<ComponentProps<'option'>>(child)||child.type!=='option')return [];
    const text=String(child.props.children??'');
    return [{value:String(child.props.value??text),label:text,disabled:child.props.disabled} satisfies Option];
  });
  const listId=useId();
  const trigger=useRef<HTMLButtonElement>(null);
  const popup=useRef<HTMLDivElement>(null);
  const [open,setOpen]=useState(false);
  const [mounted,setMounted]=useState(false);
  const [active,setActive]=useState(-1);
  const [position,setPosition]=useState({left:0,top:0,width:0,maxHeight:240});
  const selected=options.findIndex(option=>option.value===value);
  const enabled=options.flatMap((option,index)=>option.disabled?[]:[index]);

  function show(index=selected){
    setActive(enabled.includes(index)?index:(enabled[0]??-1));
    setMounted(true);
    setOpen(true);
  }

  function choose(index:number){
    const option=options[index];
    if(!option||option.disabled)return;
    onValueChange(option.value);
    setOpen(false);
    trigger.current?.focus();
  }

  useLayoutEffect(()=>{
    if(!open)return;
    function place(){
      const rect=trigger.current?.getBoundingClientRect();
      if(!rect)return;
      const below=innerHeight-rect.bottom-12;
      const above=rect.top-12;
      const height=Math.min(240,(popup.current?.scrollHeight??240)+2);
      const flip=below<height&&above>below;
      const maxHeight=Math.max(40,Math.min(240,flip?above:below));
      setPosition({left:rect.left,top:flip?rect.top-6-Math.min(height,maxHeight):rect.bottom+6,width:rect.width,maxHeight});
    }
    place();
    window.addEventListener('resize',place);
    window.addEventListener('scroll',place,true);
    return ()=>{
      window.removeEventListener('resize',place);
      window.removeEventListener('scroll',place,true);
    };
  },[open]);

  useEffect(()=>{
    if(open||!mounted)return;
    const reduced=matchMedia('(prefers-reduced-motion: reduce)').matches||document.documentElement.classList.contains('desktop-no-motion');
    const timer=window.setTimeout(()=>setMounted(false),reduced?0:150);
    return ()=>clearTimeout(timer);
  },[open,mounted]);

  useEffect(()=>{
    if(!open)return;
    function outside(event:PointerEvent){
      if(event.target instanceof Node&&!trigger.current?.contains(event.target)&&!popup.current?.contains(event.target))setOpen(false);
    }
    document.addEventListener('pointerdown',outside);
    return ()=>document.removeEventListener('pointerdown',outside);
  },[open]);

  useEffect(()=>{
    if(open&&active>=0)document.getElementById(listId+'-'+active)?.scrollIntoView({block:'nearest'});
  },[open,active,listId]);

  function keyDown(event:KeyboardEvent<HTMLButtonElement>){
    const {key}=event;
    if(key==='Tab'){setOpen(false);return;}
    if(key==='Escape'&&open){event.preventDefault();event.stopPropagation();setOpen(false);return;}
    if(key==='Enter'||key===' '){
      event.preventDefault();
      if(open)choose(active);else show();
      return;
    }
    if(['ArrowDown','ArrowUp','Home','End'].includes(key)){
      event.preventDefault();
      const last=enabled.length-1;
      const next=key==='Home'?0:key==='End'?last:Math.max(0,Math.min(last,enabled.indexOf(active)+(key==='ArrowDown'?1:-1)));
      if(open)setActive(enabled[next]??-1);
      else show(key==='ArrowUp'||key==='End'?enabled[last]:key==='Home'?enabled[0]:selected);
    }else if(open&&key.length===1&&!event.ctrlKey&&!event.metaKey&&!event.altKey){
      const index=enabled.find(i=>options[i].label.toLocaleLowerCase().startsWith(key.toLocaleLowerCase()));
      if(index!==undefined){event.preventDefault();setActive(index);}
    }
  }

  return <>
    <button id={id} ref={trigger} type="button" className={`${className??''} choice-trigger`}
      role="combobox" aria-label={label} aria-haspopup="listbox" aria-expanded={open}
      aria-controls={open?listId:undefined} aria-activedescendant={open&&active>=0?listId+'-'+active:undefined}
      disabled={disabled} onKeyDown={keyDown} onClick={()=>open?setOpen(false):show()}>
      <span>{options[selected]?.label??'Выбрать'}</span><Icon name="chevron" size={17}/>
    </button>
    {mounted&&createPortal(<div id={listId} ref={popup} className="choice-popup" role="listbox"
      aria-label={label??'Варианты выбора'} aria-hidden={!open} data-state={open?'open':'closed'} style={position}>
      {options.map((option,i)=><div key={option.value} id={listId+'-'+i} role="option"
        aria-selected={i===selected} aria-disabled={option.disabled} data-highlighted={i===active}
        onPointerMove={()=>{if(!option.disabled)setActive(i)}} onPointerDown={event=>event.preventDefault()}
        onClick={()=>choose(i)}>
        <span>{option.label}</span>{i===selected&&<Icon name="check" size={15}/>}
      </div>)}
    </div>,document.body)}
  </>;
}
