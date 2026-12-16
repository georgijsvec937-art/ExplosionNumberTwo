Shader "Studio/Model PBR" {
 Properties {
  _MainTex("Base colour", 2D)="white" {}
  _Packed("Occlusion, roughness, metallic", 2D)="white" {}
  [Normal] _NormalMap("Tangent normal", 2D)="bump" {}
  _Tint("Linear tint",Vector)=(1,1,1,1)
  _Factors("Metal, roughness, normal, vertex colour",Vector)=(0,1,1,0)
  _Cull("Cull mode",Float)=2
  _Occlusion("Packed occlusion", Range(0,1))=1
  _Spec("Dielectric specular",Range(0,1))=1
 }
 SubShader {
 Tags { "RenderType"="Opaque" }
 Cull [_Cull]
 CGPROGRAM
 #pragma surface surf StandardSpecular fullforwardshadows addshadow
 #pragma target 3.0
 #include "UnityStandardUtils.cginc"
 sampler2D _MainTex,_Packed,_NormalMap;
 float4 _Tint,_Factors;
 half _Spec, _Occlusion;
 struct Input {float2 uv_MainTex; float4 color:COLOR; float facing:VFACE;};
 void surf(Input IN,inout SurfaceOutputStandardSpecular o) {
   half3 c=tex2D(_MainTex,IN.uv_MainTex).rgb*_Tint.rgb*lerp(half3(1,1,1),IN.color.rgb,_Factors.w);
   half3 packed=tex2D(_Packed,IN.uv_MainTex).rgb;
   half metal=packed.b*_Factors.x;
   o.Albedo=c*(1-metal);
   o.Specular=lerp(half3(.04,.04,.04)*_Spec,c,metal);
   o.Smoothness=saturate(1-packed.g*_Factors.y);
   o.Occlusion=lerp(1,packed.r,_Occlusion);
   o.Normal=UnpackScaleNormal(tex2D(_NormalMap,IN.uv_MainTex),_Factors.z);
   o.Normal.z *= IN.facing < 0 ? -1 : 1;
   o.Alpha=1;
 }
 ENDCG
 }
 Fallback "Standard"
}
