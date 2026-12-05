import type {PointerEvent} from 'react';

function sway(event:PointerEvent<HTMLDivElement>){
  if(event.pointerType!=='mouse'||matchMedia('(prefers-reduced-motion: reduce)').matches||
    document.documentElement.classList.contains('desktop-no-motion'))return;
  for(const light of event.currentTarget.querySelectorAll<HTMLElement>('i')){
    const bounds=light.getBoundingClientRect();
    const distance=bounds.left+bounds.width/2-event.clientX;
    const strength=Math.max(0,1-Math.abs(distance)/80);
    light.style.setProperty('--sway',`${Math.sign(distance)*strength*23}deg`);
  }
}

export default function WinterGarland(){
  return <div className="winter-garland" aria-hidden="true" onPointerMove={sway}
    onPointerLeave={event=>event.currentTarget.querySelectorAll('i').forEach(light=>light.style.removeProperty('--sway'))}>
    {Array.from({length:24},(_,index)=><i key={index}/>)}
  </div>;
}
