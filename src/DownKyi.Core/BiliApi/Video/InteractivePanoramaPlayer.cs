namespace DownKyi.Core.BiliApi.Video;

internal static class InteractivePanoramaPlayer
{
    internal const string Script = """
function createPanorama(video,status,onReady,onError){
 const canvas=document.getElementById('panorama'),input=document.getElementById('panoramaFiles');
 document.getElementById('panoramaSetup').hidden=false;canvas.hidden=false;video.classList.add('panorama-controls');
 const gl=canvas.getContext('webgl',{alpha:false,antialias:false,preserveDrawingBuffer:true});let files=null,objectUrl=null,yaw=0,pitch=0,fov=80,drag=null,failed=false,lastFrame='';
 function problem(message){failed=true;input.disabled=true;onError();document.getElementById('panoramaProblem').textContent=message;}
 if(!gl){problem('此浏览器无法使用 WebGL 全景播放，请使用支持 WebGL 的浏览器。');return {ready:()=>false,source:()=>''};}
 function shader(type,source){const result=gl.createShader(type);gl.shaderSource(result,source);gl.compileShader(result);if(!gl.getShaderParameter(result,gl.COMPILE_STATUS))throw Error('shader');return result;}
 let program;
 try{
  program=gl.createProgram();gl.attachShader(program,shader(gl.VERTEX_SHADER,'attribute vec2 p;varying vec2 uv;void main(){uv=p;gl_Position=vec4(p,0.,1.);}'));
  gl.attachShader(program,shader(gl.FRAGMENT_SHADER,'precision highp float;varying vec2 uv;uniform sampler2D image;uniform float aspect;uniform float scale;uniform float yaw;uniform float pitch;void main(){vec3 d=normalize(vec3(uv.x*aspect*scale,uv.y*scale,1.));float cp=cos(pitch),sp=sin(pitch);d=vec3(d.x,cp*d.y+sp*d.z,-sp*d.y+cp*d.z);float cy=cos(yaw),sy=sin(yaw);d=vec3(cy*d.x+sy*d.z,d.y,-sy*d.x+cy*d.z);vec2 t=vec2(fract(.5+atan(d.x,d.z)/6.28318530718),.5+asin(clamp(d.y,-1.,1.))/3.14159265359);gl_FragColor=texture2D(image,t);}'));
  gl.linkProgram(program);if(!gl.getProgramParameter(program,gl.LINK_STATUS))throw Error('program');gl.useProgram(program);
  const buffer=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,buffer);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,1,-1,-1,1,1,1]),gl.STATIC_DRAW);
  const position=gl.getAttribLocation(program,'p');gl.enableVertexAttribArray(position);gl.vertexAttribPointer(position,2,gl.FLOAT,false,0,0);
  gl.activeTexture(gl.TEXTURE0);const texture=gl.createTexture();gl.bindTexture(gl.TEXTURE_2D,texture);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL,true);gl.uniform1i(gl.getUniformLocation(program,'image'),0);
 }catch{problem('无法初始化全景画面，请检查浏览器的 WebGL 支持。');return {ready:()=>false,source:()=>''};}
 const expected=new Set(Object.values(story.nodes).map(node=>decodeURIComponent(node.media.split('/').at(-1))));
 input.addEventListener('change',()=>{
 if(failed)return;
  const selected=new Map();for(const file of input.files){if(expected.has(file.name)){if(selected.has(file.name)){status.textContent='文件夹中有重复的片段名称，请选择本作品的 videos 文件夹。';return;}selected.set(file.name,file);}}
  if([...expected].some(name=>!selected.has(name))){status.textContent='缺少影片片段，请选择本作品完整的 videos 文件夹。';return;}
  files=selected;status.textContent='拖动画面可转动视角，滚轮可缩放。';onReady();
 });
 canvas.addEventListener('pointerdown',event=>{
 if(drag||failed)return;
 drag={id:event.pointerId,x:event.clientX,y:event.clientY};canvas.setPointerCapture(event.pointerId);
});
 canvas.addEventListener('pointermove',event=>{if(!drag||drag.id!==event.pointerId)return;const scale=fov*Math.PI/180/Math.max(1,canvas.clientHeight);yaw-=(event.clientX-drag.x)*scale;pitch=Math.max(-1.5,Math.min(1.5,pitch+(event.clientY-drag.y)*scale));drag.x=event.clientX;drag.y=event.clientY;});
 function endDrag(event){if(drag?.id===event.pointerId)drag=null;}
for(const name of ['pointerup','pointercancel','lostpointercapture'])canvas.addEventListener(name,endDrag);
 canvas.addEventListener('wheel',event=>{event.preventDefault();fov=Math.max(35,Math.min(110,fov+Math.sign(event.deltaY)*5));},{passive:false});
 canvas.addEventListener('keydown',event=>{const step=.12;if(event.key==='ArrowLeft')yaw-=step;else if(event.key==='ArrowRight')yaw+=step;else if(event.key==='ArrowUp')pitch=Math.min(1.5,pitch+step);else if(event.key==='ArrowDown')pitch=Math.max(-1.5,pitch-step);else return;event.preventDefault();});
 canvas.addEventListener('webglcontextlost',event=>{event.preventDefault();problem('全景画面已中断，请重新打开网页。');});
 function draw(){
  if(failed)return;requestAnimationFrame(draw);const ratio=Math.min(window.devicePixelRatio||1,2),width=Math.max(1,Math.round(canvas.clientWidth*ratio)),height=Math.max(1,Math.round(canvas.clientHeight*ratio));
  if(canvas.width!==width||canvas.height!==height){canvas.width=width;canvas.height=height;}gl.viewport(0,0,width,height);
  if(video.readyState<2)return;const frame=[video.currentSrc,video.currentTime,width,height,yaw,pitch,fov].join(':');if(frame===lastFrame)return;lastFrame=frame;
  try{gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,gl.RGBA,gl.UNSIGNED_BYTE,video);if(gl.getError()!==gl.NO_ERROR)throw Error('texture');}catch{problem('无法渲染全景影片，请检查浏览器和显卡是否支持此影片分辨率。');return;}
  gl.uniform1f(gl.getUniformLocation(program,'aspect'),width/height);gl.uniform1f(gl.getUniformLocation(program,'scale'),Math.tan(fov*Math.PI/360));gl.uniform1f(gl.getUniformLocation(program,'yaw'),yaw);gl.uniform1f(gl.getUniformLocation(program,'pitch'),pitch);gl.drawArrays(gl.TRIANGLE_STRIP,0,4);
 }
 requestAnimationFrame(draw);
 return {ready:()=>!!files&&!failed,source:path=>{if(objectUrl)URL.revokeObjectURL(objectUrl);objectUrl=URL.createObjectURL(files.get(decodeURIComponent(path.split('/').at(-1))));return objectUrl;}};
}
""";
}
