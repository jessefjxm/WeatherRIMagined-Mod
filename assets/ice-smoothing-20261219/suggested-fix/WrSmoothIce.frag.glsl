#version 450

layout(location = 1) in vec2 vUv;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color;        // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _MainTex_ST;   // @default = vec4(0.0, 0.0, 1.0, 1.0)
    vec4 _WrSmoothEis;  // @default = vec4(300.0, 300.0, 0.1, 0.0)
} uMaterial;

layout(set = 2, binding = 1) uniform sampler2D _MainTex;
layout(set = 2, binding = 2) uniform sampler2D _WrSmoothMask;

float streu(vec2 p)
{
    vec3 q = fract(vec3(p.xyx) * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return fract((q.x + q.y) * q.z);
}

float rausch(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = streu(i);
    float b = streu(i + vec2(1.0, 0.0));
    float c = streu(i + vec2(0.0, 1.0));
    float d = streu(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

// vUv.y increases with map z; the 4x mask texture was uploaded with row 0 = map z 0.
vec4 karte(vec2 w)
{
    vec2 groesse = uMaterial._WrSmoothEis.xy;
    return texture(_WrSmoothMask, vec2(w.x / groesse.x, w.y / groesse.y));
}

void main()
{
    vec2 w = vUv * uMaterial._WrSmoothEis.xy;
    vec2 zug = vec2(rausch(w * 0.33), rausch(w * 0.33 + 31.7)) - 0.5;
    vec2 fein = vec2(rausch(w * 1.4 + 5.0), rausch(w * 1.4 + 77.0)) - 0.5;
    vec2 weit = vec2(rausch(w * 0.13 + 9.0), rausch(w * 0.13 + 53.0)) - 0.5;
    vec2 v = w + weit * 2.6 + zug * 1.3 + fein * 0.3;
    vec4 summe = vec4(0.0);
    for (int x = -1; x <= 1; x++)
    {
        for (int z = -1; z <= 1; z++)
        {
            summe += karte(v + vec2(float(x), float(z)) * 0.75);
        }
    }
    summe /= 9.0;
    float m = summe.r;
    float nass = smoothstep(0.35, 0.6, karte(w).b);
    float decke = smoothstep(0.1, 0.2, m) * nass;
    if (decke < 0.01)
    {
        discard;
    }
    vec3 farbe = texture(_MainTex, w * uMaterial._WrSmoothEis.z).rgb;
    farbe *= mix(vec3(1.0), vec3(0.8, 0.87, 0.94), summe.g);
    float rand = 1.0 - smoothstep(0.24, 0.55, m);
    farbe = mix(farbe, vec3(0.93, 0.96, 0.98), rand * (0.3 + 0.25 * rausch(w * 3.1)));
    outColor = vec4(farbe, decke * mix(0.82, 1.0, smoothstep(0.24, 0.5, m)));
}
