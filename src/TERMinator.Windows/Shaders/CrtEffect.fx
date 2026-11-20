//-----------------------------------------------------------------------------
// TERMinator CRT / scanline shader (ps_3_0)
//
// Applied to the terminal canvas as a WPF ShaderEffect. Every knob is a
// separate constant register so the options dialog can drive them live while
// a BBS session is running.
//
// Rebuild with:
//   fxc /T ps_3_0 /E main /Fo CrtEffect.ps CrtEffect.fx
// The compiled .ps is checked in, so a normal build needs no HLSL compiler.
//-----------------------------------------------------------------------------

sampler2D Input          : register(s0);

float  Curvature         : register(c0);   // 0 = flat, 1 = strongly bowed tube
float  ScanlineIntensity : register(c1);   // 0..1 depth of the raster lines
float  ScanlineCount     : register(c2);   // raster lines down the screen
float  MaskIntensity     : register(c3);   // 0..1 aperture-grille strength
float  MaskPitch         : register(c4);   // output pixels per RGB triad
float  Glow              : register(c5);   // phosphor bloom amount
float  Vignette          : register(c6);   // corner darkening (exponent)
float  Brightness        : register(c7);   // output gain
float  Aberration        : register(c8);   // R/B horizontal separation
float  Flicker           : register(c9);   // mains-hum brightness wobble
float  Time              : register(c10);  // seconds, animated by the host
float2 TexelSize         : register(c11);  // 1/width, 1/height of the input (whole element)
float4 Tint              : register(c12);  // monochrome phosphor color
float  TintAmount        : register(c13);  // 0 = full color, 1 = monochrome
float2 OutputSize        : register(c14);  // picture size in device pixels
float  Overscan          : register(c15);  // pulls the picture back inside the curve
float  BloomThreshold    : register(c16);  // only pixels above this bloom
float  BeamWidth         : register(c17);  // raster beam thickness, 0..1
float  Interlace         : register(c18);  // alternating-field dimming
float  VerticalHold      : register(c19);  // rolling hum bar
float  Noise             : register(c20);  // static / snow
float  ScanSweep         : register(c21);  // bright refresh line sweeping down
float4 PictureRect       : register(c22);  // picture x, y, w, h as fractions of the element
                                           // (0,0,1,1 = whole element). Outside it the
                                           // input passes through untouched, so the
                                           // letterbox bands stay plain black.

static const float PI = 3.14159265f;

// Barrel-distort the sample position so the picture bows out like a tube face,
// then divide back down so the source edges land on the screen edges instead of
// being pushed off it. Without the overscan term a strong curve simply clips
// the outer rows and columns.
float2 CurveUV(float2 uv, float amount, float overscan)
{
    uv = uv * 2.0f - 1.0f;
    float2 off = abs(uv.yx) * float2(0.1666667f, 0.25f);
    uv += uv * off * off * amount;
    uv /= (1.0f + overscan);
    return uv * 0.5f + 0.5f;
}

// Cheap value noise — enough for grain, and it costs one sin.
float Hash(float2 p)
{
    return frac(sin(dot(p, float2(12.9898f, 78.233f))) * 43758.5453f);
}

float4 main(float2 uvEl : TEXCOORD0) : COLOR
{
    // Work in picture-local coordinates: 0..1 across the picture rect, so the
    // tube (curve, vignette, raster, grille) covers the picture and not the
    // bands beside it. Pixels outside the rect are left exactly as drawn.
    float2 pr = max(PictureRect.zw, 0.0001f);
    float2 uv0 = (uvEl - PictureRect.xy) / pr;
    if (uv0.x < 0.0f || uv0.x > 1.0f || uv0.y < 0.0f || uv0.y > 1.0f)
        return tex2D(Input, uvEl);

    // Rolling hum bar: a soft band drifting up the screen that both darkens
    // and slightly pulls the picture, the way a tube with the vertical hold
    // just off does.
    float barPhase = frac(uv0.y - Time * 0.12f);
    float bar = pow(saturate(sin(barPhase * PI)), 8.0f);

    float2 uvIn = uv0;
    uvIn.y += VerticalHold * 0.004f * bar;

    float2 uv = CurveUV(uvIn, Curvature * 2.0f, Overscan);

    // Anything the curvature pushed off the tube face contributes nothing.
    float2 bounds = step(0.0f, uv) * step(uv, 1.0f);
    float inside = bounds.x * bounds.y;

    float2 cuv = PictureRect.xy + saturate(uv) * pr;
    float4 center = tex2D(Input, cuv);
    float alpha = center.a;

    // Chromatic aberration: pull red and blue apart horizontally.
    float ab = Aberration * TexelSize.x * 4.0f;
    float3 col;
    float xMin = PictureRect.x;
    float xMax = PictureRect.x + pr.x;
    col.r = tex2D(Input, float2(clamp(cuv.x + ab, xMin, xMax), cuv.y)).r;
    col.g = center.g;
    col.b = tex2D(Input, float2(clamp(cuv.x - ab, xMin, xMax), cuv.y)).b;

    // Phosphor glow: cheap 8-tap ring blur, thresholded so only genuinely
    // bright pixels bloom instead of the whole picture going soft.
    float2 o = TexelSize * 1.5f;
    float3 g  = tex2D(Input, cuv + float2( o.x, 0.0f)).rgb;
    g += tex2D(Input, cuv + float2(-o.x, 0.0f)).rgb;
    g += tex2D(Input, cuv + float2(0.0f,  o.y)).rgb;
    g += tex2D(Input, cuv + float2(0.0f, -o.y)).rgb;
    g += tex2D(Input, cuv + float2( o.x,  o.y)).rgb;
    g += tex2D(Input, cuv + float2(-o.x,  o.y)).rgb;
    g += tex2D(Input, cuv + float2( o.x, -o.y)).rgb;
    g += tex2D(Input, cuv + float2(-o.x, -o.y)).rgb;
    g *= 0.125f;
    g = max(g - BloomThreshold, 0.0f) / max(1.0f - BloomThreshold, 0.001f);
    col += g * Glow;

    // Monochrome phosphor (green/amber/white tubes).
    float lum = dot(col, float3(0.299f, 0.587f, 0.114f));
    col = lerp(col, lum * Tint.rgb, TintAmount);

    // Raster lines. The beam is a gaussian across the line rather than a plain
    // cosine, so BeamWidth can go from a soft wide sweep to a tight bright
    // filament with dark gaps either side.
    float linePos = frac(uv.y * ScanlineCount) - 0.5f;
    float sigma = max(BeamWidth * BeamWidth * 0.25f, 0.0001f);
    float beam = exp(-(linePos * linePos) / sigma);
    col *= lerp(1.0f, beam, ScanlineIntensity);

    // Interlace: dim alternate raster lines, swapping fields every frame.
    float field = fmod(floor(Time * 60.0f), 2.0f);
    float odd = fmod(floor(uv.y * ScanlineCount), 2.0f);
    col *= 1.0f - Interlace * 0.5f * abs(odd - field);

    // Aperture grille, measured in real output pixels so it stays put when
    // the window is resized.
    float m = frac(uv0.x * OutputSize.x / max(MaskPitch, 1.0f)) * 3.0f;
    float3 mask;
    mask.r = saturate(1.0f - abs(m - 0.5f));
    mask.g = saturate(1.0f - abs(m - 1.5f));
    mask.b = saturate(1.0f - abs(m - 2.5f));
    col *= lerp(1.0f.xxx, saturate(mask * 1.5f + 0.25f), MaskIntensity);

    // Vignette.
    float2 v = uv * (1.0f - uv);
    col *= pow(saturate(v.x * v.y * 16.0f), Vignette);

    // Rolling bar darkening.
    col *= 1.0f - VerticalHold * 0.30f * bar;

    // Mains-hum flicker.
    col *= 1.0f + Flicker * 0.08f * sin(Time * 47.0f);

    col *= Brightness;

    // Rolling refresh line: a bright band sweeping down the tube, the way an
    // out-of-sync CRT shows its own scan. Mostly proportional to what is
    // already lit, plus a small additive floor so the sweep stays visible
    // crossing black areas.
    float sweepY = frac(Time * 0.30f);
    float sd = abs(uv.y - sweepY);
    sd = min(sd, 1.0f - sd);                       // wrap instead of popping
    float sweep = exp(-(sd * sd) / 0.0004f);
    col += (col * 0.8f + 0.05f) * sweep * ScanSweep;

    // Static / snow, added last so the grain sits on top of the picture.
    float grain = Hash(uv0 * OutputSize + Time * 60.0f) - 0.5f;
    col += grain * Noise * 0.35f;

    col *= inside;
    alpha *= inside;

    // WPF works in premultiplied alpha — never let a channel exceed alpha.
    col = min(saturate(col), alpha.xxx);
    return float4(col, alpha);
}
