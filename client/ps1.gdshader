// The PS1 look, a port of eureka-site prototype/ps1.js (MIT): every vertex snapped to the coarse virtual snap grid (not a low-res framebuffer), affine texture coordinates,
// unfiltered texels, per-vertex (Gouraud) light and fog. The arithmetic is the console's, in raw sRGB values with no colour management (untagged uniforms and textures):
// when OUTPUT_IS_SRGB is false (Forward+, hdr_2d=false), ALBEDO converts via IEC 61966-2-1 srgb_to_linear(clamp(c, 0, 1)) to cancel Tonemapper.Linear's
// linear->sRGB write into the 8-bit 2D buffer (TRANSLUCENT blend_mix blends in linear space under Forward+). The framebuffer's colour depth and dither are ps1_post.gdshader. Look owns every number.
// Look.Ps1 makes the translucent variant by defining TRANSLUCENT ahead of this source: blended, no depth write, both faces.
shader_type spatial;
#ifdef TRANSLUCENT
render_mode unshaded, blend_mix, depth_draw_never, cull_disabled;
#else
render_mode unshaded, cull_back;
#endif

global uniform vec2 ps1_snap_res;
global uniform vec3 ps1_key_dir;
global uniform vec3 ps1_key_color;
global uniform vec3 ps1_ambient;
global uniform vec3 ps1_fog_color;
global uniform float ps1_fog_near;
global uniform float ps1_fog_far;
global uniform vec3 ps1_glow_pos;
global uniform vec3 ps1_glow_color;
global uniform float ps1_glow_energy;
global uniform vec3 ps1_spot_pos;
global uniform vec3 ps1_spot_dir;
global uniform vec3 ps1_spot_color;
global uniform float ps1_spot_energy;

uniform sampler2D albedo_tex : hint_default_white, filter_nearest, repeat_enable;
uniform vec3 tint = vec3(1.0);
uniform vec3 stain_color = vec3(0.52, 0.02, 0.03);
uniform float alpha = 1.0;
uniform bool emissive = false;
uniform float tile = 0.0; // metres per texture repeat on the world's axes; 0 takes the mesh's own UV
uniform bool tile_local = false;

varying vec3 auv;
varying vec3 light;
varying float fog;
varying float v_stain;

void vertex() {
	vec4 mv = MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
	vec4 clip = PROJECTION_MATRIX * mv;
	if (clip.w > 0.05) {
		vec2 h = ps1_snap_res * 0.5;
		clip.xy = floor(clip.xy / clip.w * h + 0.5) / h * clip.w; // the GTE had no sub-pixel precision
	}
	POSITION = clip;

	vec3 p = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vec3 n = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	vec2 uv = UV;
	if (tile > 0.0) {
		vec3 tp = tile_local ? VERTEX : p;
		vec3 tn = tile_local ? normalize(NORMAL) : n;
		vec3 a = abs(tn);
		uv = (a.y >= a.x && a.y >= a.z ? tp.xz : (a.x >= a.z ? tp.zy : tp.xy)) / tile;
	}
	auv = vec3(uv * clip.w, clip.w); // pre-multiplied by w: the GPU's perspective division cancels, the texture is affine

	vec3 to_glow = ps1_glow_pos - p;
	float d = length(to_glow);
	float near = clamp(1.0 - d / 0.9, 0.0, 1.0);
	vec3 glow = ps1_glow_color * ps1_glow_energy * max(dot(n, to_glow / max(d, 1e-4)), 0.0) * near * near;
	vec3 from_spot = p - ps1_spot_pos;
	float spot_d = length(from_spot);
	vec3 spot_ray = from_spot / max(spot_d, 1e-4);
	float spot_cone = smoothstep(0.75, 0.94, dot(spot_ray, normalize(ps1_spot_dir)));
	float spot_atten = clamp(1.0 - spot_d / 6.0, 0.0, 1.0);
	vec3 spot = ps1_spot_color * ps1_spot_energy * spot_cone * max(dot(n, -spot_ray), 0.0) * spot_atten * spot_atten;
	light = emissive ? vec3(1.0) : ps1_ambient + ps1_key_color * max(dot(n, ps1_key_dir), 0.0) + glow + spot;
	fog = smoothstep(ps1_fog_near, ps1_fog_far, -mv.z);
	v_stain = clamp(1.0 - COLOR.a, 0.0, 1.0);
}

vec3 srgb_to_linear(vec3 c) {
	c = clamp(c, 0.0, 1.0);
	return mix(pow((c + 0.055) / 1.055, vec3(2.4)), c / 12.92, lessThanEqual(c, vec3(0.04045)));
}

void fragment() {
	vec3 c = texture(albedo_tex, auv.xy / auv.z).rgb * tint * light;
	c = mix(c, stain_color * light, v_stain);
	c = mix(c, ps1_fog_color, fog);
	ALBEDO = OUTPUT_IS_SRGB ? c : srgb_to_linear(c);
#ifdef TRANSLUCENT
	float tex_a = texture(albedo_tex, auv.xy / auv.z).a;
	if (tex_a < 0.5) discard;
	ALPHA = alpha * tex_a;
#endif
}
