/*
 * ring_peer.c - a 9ring peer built on Harvey's own libdraw9 (draw9ring.c, draw9codec.c),
 * so the C# ends are checked against Harvey's message layout, envelope and blit.
 *
 *   ring_peer present9 <socket> <shmdir> <out> <fbw> <fbh>
 *	serve one connection as present9 does: attach the segment a TRESIZE names, blit each
 *	TPRESENT's damage into an XRGB32 panel with d9r_blit_rect, at the TPRESENT's rot;
 *	at end of connection write the panel to <out>.
 *   ring_peer draw9d <socket> <shmdir>
 *	talk to present9 as draw9d does: TINFO, TRESIZE of a 16x8 RGBA32 surface in segment
 *	d9scr filled with a pattern, a TPRESENT of all of it, a TCTL orient 2.
 *
 * Segments are files <shmdir>/draw9.<name>, as Draw9ShmSegments keeps them.
 */

#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

#include "draw9ring.h"

static void *
seg_map(const char *dir, const char *name, unsigned size, int create)
{
	char path[512];
	int fd;
	void *va;

	snprintf(path, sizeof path, "%s/draw9.%s", dir, name);
	fd = open(path, create ? (O_RDWR | O_CREAT | O_TRUNC) : O_RDWR, 0600);
	if(fd < 0)
		return NULL;
	if(create && ftruncate(fd, size) < 0){
		close(fd);
		return NULL;
	}
	va = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
	close(fd);
	return va == MAP_FAILED ? NULL : va;
}

static int
unix_socket(const char *path, int listen_too)
{
	struct sockaddr_un a;
	int s = socket(AF_UNIX, SOCK_STREAM, 0);

	if(s < 0)
		return -1;
	memset(&a, 0, sizeof a);
	a.sun_family = AF_UNIX;
	strncpy(a.sun_path, path, sizeof a.sun_path - 1);
	if(listen_too){
		unlink(path);
		if(bind(s, (struct sockaddr *)&a, sizeof a) < 0 || listen(s, 1) < 0)
			return -1;
		printf("listening\n");
		fflush(stdout);
		return accept(s, NULL, NULL);
	}
	if(connect(s, (struct sockaddr *)&a, sizeof a) < 0)
		return -1;
	return s;
}

static int
present9(char **argv)
{
	const char *dir = argv[3], *out = argv[4];
	d9_u32 fbw = (d9_u32)atoi(argv[5]), fbh = (d9_u32)atoi(argv[6]);
	d9_u8 *fb = calloc(fbw * fbh, 4), *src = NULL;
	static d9_u8 buf[4096];
	D9SurfDesc cur;
	d9_u32 count = 0, rot = 0;
	d9_u8 type;
	d9_u16 tag;
	int fd, n;
	FILE *f;

	memset(&cur, 0, sizeof cur);
	fd = unix_socket(argv[2], 1);
	if(fd < 0 || fb == NULL)
		return 2;
	while((n = d9r_recv(fd, &type, &tag, buf, sizeof buf)) >= 0){
		switch(type){
		case D9R_TRESIZE:
			if(n != (int)sizeof(D9SurfDesc))
				return 3;
			memmove(&cur, buf, sizeof cur);
			src = seg_map(dir, cur.segname, cur.stride * cur.h, 0);
			if(src == NULL)
				return 4;
			d9r_send(fd, D9R_RRESIZE, tag, &cur, sizeof cur);
			break;
		case D9R_TPRESENT: {
			D9PresentMsg pm;
			D9Rect dmg;
			if(n != (int)sizeof pm)
				return 5;
			memmove(&pm, buf, sizeof pm);
			if(pm.gen == cur.gen && src != NULL){
				dmg.minx = pm.minx;
				dmg.miny = pm.miny;
				dmg.maxx = pm.maxx;
				dmg.maxy = pm.maxy;
				rot = pm.rot & 3U;
				d9r_blit_rect(fb, fbw, fbh, fbw * 4, D9_XRGB32,
					src, cur.w, cur.h, cur.stride, cur.chan, dmg, rot);
				count++;
			}
			d9r_send(fd, D9R_RPRESENT, tag, &count, sizeof count);
			break;
		}
		case D9R_TCTL: {
			D9CtlMsg cm;
			if(n != (int)sizeof cm)
				return 6;
			memmove(&cm, buf, sizeof cm);
			if(cm.op == D9R_CTL_ORIENT)
				rot = cm.arg & 3U;
			d9r_send(fd, D9R_RCTL, tag, &rot, sizeof rot);
			break;
		}
		default:
			d9r_send(fd, D9R_RERROR, tag, "unknown op", 10);
			break;
		}
	}
	f = fopen(out, "wb");
	if(f == NULL || fwrite(fb, 4, fbw * fbh, f) != fbw * fbh)
		return 7;
	fclose(f);
	printf("presents %u\n", count);
	return 0;
}

static int
draw9d(char **argv)
{
	const char *dir = argv[3];
	D9SurfDesc sd, info, ack;
	D9PresentMsg pm;
	D9CtlMsg cm;
	d9_u8 rtype, *seg;
	d9_u32 count = 0, rot = 0, x, y;
	int fd;

	fd = unix_socket(argv[2], 0);
	if(fd < 0)
		return 2;
	if(d9r_rpc(fd, D9R_TINFO, 1, NULL, 0, &rtype, &info, sizeof info) != (int)sizeof info
	   || rtype != D9R_RINFO)
		return 3;
	printf("info %u %u %u %u %u\n", info.w, info.h, info.stride, info.chan, info.rot);

	memset(&sd, 0, sizeof sd);
	sd.gen = 1;
	sd.w = 16;
	sd.h = 8;
	sd.stride = 64;
	sd.chan = D9_RGBA32;
	strcpy(sd.segname, "d9scr");
	seg = seg_map(dir, "d9scr", sd.stride * sd.h, 1);
	if(seg == NULL)
		return 4;
	for(y = 0; y < sd.h; y++)
		for(x = 0; x < sd.w; x++){
			d9_u8 *p = seg + y * sd.stride + x * 4;
			p[0] = (d9_u8)(x * 16);
			p[1] = (d9_u8)(y * 32);
			p[2] = (d9_u8)(x ^ y);
			p[3] = 0xff;
		}
	if(d9r_rpc(fd, D9R_TRESIZE, 2, &sd, sizeof sd, &rtype, &ack, sizeof ack) != (int)sizeof ack
	   || rtype != D9R_RRESIZE)
		return 5;

	memset(&pm, 0, sizeof pm);
	pm.gen = 1;
	pm.maxx = 16;
	pm.maxy = 8;
	if(d9r_rpc(fd, D9R_TPRESENT, 3, &pm, sizeof pm, &rtype, &count, sizeof count) != 4
	   || rtype != D9R_RPRESENT)
		return 6;
	printf("presents %u\n", count);

	cm.op = D9R_CTL_ORIENT;
	cm.arg = 2;
	if(d9r_rpc(fd, D9R_TCTL, 4, &cm, sizeof cm, &rtype, &rot, sizeof rot) != 4
	   || rtype != D9R_RCTL)
		return 7;
	printf("rot %u\n", rot);
	close(fd);
	return 0;
}

int
main(int argc, char **argv)
{
	if(argc == 7 && strcmp(argv[1], "present9") == 0)
		return present9(argv);
	if(argc == 4 && strcmp(argv[1], "draw9d") == 0)
		return draw9d(argv);
	fprintf(stderr, "usage: ring_peer present9 sock shmdir out fbw fbh | draw9d sock shmdir\n");
	return 1;
}
