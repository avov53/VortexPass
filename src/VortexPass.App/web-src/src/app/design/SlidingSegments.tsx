import {useLayoutEffect,useRef,useState} from 'react';

export default function SlidingSegments({label,options,active,onChange}:{
  label:string;options:readonly string[];active:number;onChange:(index:number)=>void;
}){
  const group=useRef<HTMLDivElement>(null);
  const [offsets,setOffsets]=useState<{left:number;width:number}[]>([]);
  useLayoutEffect(()=>{
    const root=group.current;
    if(!root)return;
    const measure=()=>setOffsets(Array.from(root.querySelectorAll('button'),button=>({left:button.offsetLeft,width:button.offsetWidth})));
    const observer=new ResizeObserver(measure);
    observer.observe(root);
    for(const button of root.querySelectorAll('button'))observer.observe(button);
    measure();
    return ()=>observer.disconnect();
  },[]);
  return <div ref={group} className="glass-segments sliding-segments" role="group" aria-label={label}>
    <span className="segment-indicator" aria-hidden="true" style={{width:offsets[active]?.width??0,transform:`translateX(${offsets[active]?.left??0}px)`}}/>
    {options.map((option,i)=><button type="button" key={option} aria-pressed={i===active} onClick={()=>onChange(i)}>{option}</button>)}
  </div>;
}
