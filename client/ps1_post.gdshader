// The PS1 framebuffer: native-resolution 15-bit colour with the console's 4x4 ordered dither per native pixel.
// A full-screen ColorRect under the HUD runs it.
shader_type canvas_item;

uniform sampler2D screen_tex : hint_screen_texture, filter_nearest;

const mat4 D = mat4(vec4(-4., 0., -3., 1.), vec4(2., -2., 3., -1.), vec4(-3., 1., -4., 0.), vec4(3., -1., 2., -2.));

void fragment() {
	vec3 c = textureLod(screen_tex, SCREEN_UV, 0.0).rgb * 255.0;
	ivec2 q = ivec2(mod(floor(FRAGCOORD.xy), 4.0));
	c = clamp(c + D[q.x][q.y], 0.0, 255.0);
	COLOR = vec4(floor(c / 8.0) * 8.0 / 255.0, 1.0);
}
