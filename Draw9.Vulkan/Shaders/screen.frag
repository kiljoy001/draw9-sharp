#version 450
// Shows the draw9 surface exactly: each shown pixel reads the one surface pixel the
// orientation maps it to (r quarter turns clockwise), then blank and brightness apply.
layout(set = 0, binding = 0) uniform sampler2D screen;
layout(push_constant) uniform Controls
{
    int rot;
    int blank;
    int bright;
    int width;
    int height;
} pc;
layout(location = 0) out vec4 color;

void main()
{
    if (pc.blank != 0)
    {
        color = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }
    ivec2 s = ivec2(gl_FragCoord.xy);
    ivec2 p = s;
    if (pc.rot == 1)
        p = ivec2(s.y, pc.height - 1 - s.x);
    else if (pc.rot == 2)
        p = ivec2(pc.width - 1 - s.x, pc.height - 1 - s.y);
    else if (pc.rot == 3)
        p = ivec2(pc.width - 1 - s.y, s.x);
    // A window can be larger than the surface until its size catches up.
    if (p.x < 0 || p.y < 0 || p.x >= pc.width || p.y >= pc.height)
    {
        color = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }
    vec4 c = texelFetch(screen, p, 0);
    color = vec4(c.rgb * (float(pc.bright) / 255.0), c.a);
}
