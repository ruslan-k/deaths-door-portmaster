/*
 * Fast Garland-Heckbert Quadric Error Metric (QEM) edge-collapse mesh decimator.
 * Zero external dependencies; compiled with: gcc -O3 -shared -fPIC qem_decimate.c -lm -o libqem_decimate.so
 *
 * Seam & topology safety:
 *  - Coincident positions are welded into geometric vertex groups (gvid) so split
 *    UV / hard-normal seams share a single quadric & geometric position update.
 *  - Any edge joining two vertices that belong to a UV/normal seam where one side
 *    is a seam and the other is not cannot pull the seam inward (seam/boundary
 *    edges receive high boundary-plane quadric penalties and UV-discontinuous
 *    vertex merges are disallowed so UV islands never smear across textures).
 *  - Every candidate collapse checks all incident triangles for:
 *      (a) degeneracy (zero area / duplicated vertices),
 *      (b) normal inversion (dot(n_old, n_new) < cos(60 deg) == 0.5),
 *      (c) link condition (prevents non-manifold pinches across holes).
 */
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef struct {
    double a00, a01, a02, a03;
    double a11, a12, a13;
    double a22, a23;
    double a33;
} Quadric;

static inline void q_zero(Quadric *q) { memset(q, 0, sizeof(*q)); }

static inline void q_add(Quadric *dst, const Quadric *a, const Quadric *b) {
    dst->a00 = a->a00 + b->a00; dst->a01 = a->a01 + b->a01; dst->a02 = a->a02 + b->a02; dst->a03 = a->a03 + b->a03;
    dst->a11 = a->a11 + b->a11; dst->a12 = a->a12 + b->a12; dst->a13 = a->a13 + b->a13;
    dst->a22 = a->a22 + b->a22; dst->a23 = a->a23 + b->a23;
    dst->a33 = a->a33 + b->a33;
}

static inline void q_add_plane(Quadric *q, double a, double b, double c, double d, double w) {
    q->a00 += w * a * a; q->a01 += w * a * b; q->a02 += w * a * c; q->a03 += w * a * d;
    q->a11 += w * b * b; q->a12 += w * b * c; q->a13 += w * b * d;
    q->a22 += w * c * c; q->a23 += w * c * d;
    q->a33 += w * d * d;
}

static inline double q_eval(const Quadric *q, double x, double y, double z) {
    return q->a00 * x * x + 2.0 * q->a01 * x * y + 2.0 * q->a02 * x * z + 2.0 * q->a03 * x
         + q->a11 * y * y + 2.0 * q->a12 * y * z + 2.0 * q->a13 * y
         + q->a22 * z * z + 2.0 * q->a23 * z
         + q->a33;
}

static int q_solve(const Quadric *q, double *ox, double *oy, double *oz) {
    double det = q->a00 * (q->a11 * q->a22 - q->a12 * q->a12)
               - q->a01 * (q->a01 * q->a22 - q->a12 * q->a02)
               + q->a02 * (q->a01 * q->a12 - q->a11 * q->a02);
    if (fabs(det) < 1e-12) return 0;
    double inv = 1.0 / det;
    double r0 = -q->a03, r1 = -q->a13, r2 = -q->a23;
    double c00 = (q->a11 * q->a22 - q->a12 * q->a12);
    double c01 = (q->a02 * q->a12 - q->a01 * q->a22);
    double c02 = (q->a01 * q->a12 - q->a02 * q->a11);
    double c11 = (q->a00 * q->a22 - q->a02 * q->a02);
    double c12 = (q->a01 * q->a02 - q->a00 * q->a12);
    double c22 = (q->a00 * q->a11 - q->a01 * q->a01);
    *ox = (c00 * r0 + c01 * r1 + c02 * r2) * inv;
    *oy = (c01 * r0 + c11 * r1 + c12 * r2) * inv;
    *oz = (c02 * r0 + c12 * r1 + c22 * r2) * inv;
    return isfinite(*ox) && isfinite(*oy) && isfinite(*oz);
}

typedef struct {
    int32_t u, v;
    int32_t ver_u, ver_v;
    double err;
} HeapItem;

typedef struct {
    HeapItem *data;
    int size, cap;
} MinHeap;

static void heap_push(MinHeap *h, HeapItem it) {
    if (h->size >= h->cap) {
        h->cap = h->cap ? h->cap * 2 : 1024;
        h->data = (HeapItem *)realloc(h->data, (size_t)h->cap * sizeof(HeapItem));
    }
    int i = h->size++;
    h->data[i] = it;
    while (i > 0) {
        int p = (i - 1) >> 1;
        if (h->data[p].err <= h->data[i].err) break;
        HeapItem tmp = h->data[p]; h->data[p] = h->data[i]; h->data[i] = tmp;
        i = p;
    }
}

static HeapItem heap_pop(MinHeap *h) {
    HeapItem out = h->data[0];
    h->data[0] = h->data[--h->size];
    int i = 0;
    for (;;) {
        int l = 2 * i + 1, r = l + 1, m = i;
        if (l < h->size && h->data[l].err < h->data[m].err) m = l;
        if (r < h->size && h->data[r].err < h->data[m].err) m = r;
        if (m == i) break;
        HeapItem tmp = h->data[m]; h->data[m] = h->data[i]; h->data[i] = tmp;
        i = m;
    }
    return out;
}

/* Edge hash map for counting triangle incidence on geometric edges */
typedef struct {
    uint64_t key;
    int32_t count;
    int32_t used;
} EdgeSlot;

static uint64_t hash64(uint64_t x) {
    x ^= x >> 33; x *= 0xff51afd7ed558ccdULL;
    x ^= x >> 33; x *= 0xc4ceb9fe1a85ec53ULL;
    x ^= x >> 33;
    return x;
}

static inline uint64_t edge_key(int32_t a, int32_t b) {
    uint32_t lo = (uint32_t)(a < b ? a : b);
    uint32_t hi = (uint32_t)(a < b ? b : a);
    return ((uint64_t)lo << 32) | (uint64_t)hi;
}

/* Vertex adjacency list (CSR-like dynamic arrays) */
typedef struct {
    int32_t *tris;
    int count, cap;
} TriList;

static inline void tl_push(TriList *tl, int32_t t) {
    if (tl->count >= tl->cap) {
        tl->cap = tl->cap ? tl->cap * 2 : 8;
        tl->tris = (int32_t *)realloc(tl->tris, (size_t)tl->cap * sizeof(int32_t));
    }
    tl->tris[tl->count++] = t;
}

static inline void tl_remove(TriList *tl, int32_t t) {
    for (int i = 0; i < tl->count; i++) {
        if (tl->tris[i] == t) {
            tl->tris[i] = tl->tris[--tl->count];
            return;
        }
    }
}

/* Spatial position weld hash */
typedef struct {
    int32_t ix, iy, iz;
    int32_t gvid;
    int32_t used;
} PosSlot;

static uint64_t hash_pos(int32_t x, int32_t y, int32_t z) {
    uint64_t h = (uint64_t)(uint32_t)x * 73856093ULL
               ^ (uint64_t)(uint32_t)y * 19349663ULL
               ^ (uint64_t)(uint32_t)z * 83492791ULL;
    return hash64(h);
}

static inline int tri_normal(const double *p0, const double *p1, const double *p2,
                             double *nx, double *ny, double *nz, double *area2) {
    double e1x = p1[0] - p0[0], e1y = p1[1] - p0[1], e1z = p1[2] - p0[2];
    double e2x = p2[0] - p0[0], e2y = p2[1] - p0[1], e2z = p2[2] - p0[2];
    double cx = e1y * e2z - e1z * e2y;
    double cy = e1z * e2x - e1x * e2z;
    double cz = e1x * e2y - e1y * e2x;
    double len = sqrt(cx * cx + cy * cy + cz * cz);
    *area2 = len;
    if (len < 1e-12) return 0;
    double inv = 1.0 / len;
    *nx = cx * inv; *ny = cy * inv; *nz = cz * inv;
    return 1;
}

typedef struct {
    int32_t a, b, c;      /* original attribute vertex indices */
    int32_t ga, gb, gc;   /* geometric welded group IDs */
    double nx, ny, nz;    /* current unit face normal */
    int8_t alive;
} Tri;

/*
 * Check whether vertices v1 and v2 (attribute indices) belong to compatible UV/normal
 * classes for collapsing v1 -> v2, and compute the optimal placement weight t in [0, 1]
 * along the edge p(t) = (1-t)*p_u + t*p_v (or solved 3D position for interior non-seam pairs).
 *
 * Returns error cost, or < 0 if collapse is forbidden.
 */
static int compute_best_target(
    int32_t u, int32_t v,
    const double *pos, const int32_t *ver, const int8_t *is_border,
    const int8_t *is_uv_seam, const int8_t *is_norm_seam,
    const float *uv0, const float *norm, const int32_t *gvid_of,
    const Quadric *quads, const Tri *tris, const TriList *g_tris,
    double bbox_diag,
    double out_p[3], double *out_t, double *out_err
) {
    int32_t gu = gvid_of[u], gv = gvid_of[v];
    if (gu == gv) return 0;

    /* Forbid collapsing a border/seam vertex into a non-border interior?
       We allow collapsing border/seam onto border/seam, or interior onto border/seam (pin to border/seam). */
    int bu = is_border[gu], bv = is_border[gv];
    int su = is_uv_seam[gu] || is_norm_seam[gu];
    int sv = is_uv_seam[gv] || is_norm_seam[gv];

    /* Disallow collapsing across different border/seam statuses except interior -> border/seam */
    Quadric q;
    q_add(&q, &quads[gu], &quads[gv]);

    const double *pu = &pos[3 * gu];
    const double *pv = &pos[3 * gv];
    double dx = pv[0] - pu[0], dy = pv[1] - pu[1], dz = pv[2] - pu[2];
    double elen = sqrt(dx * dx + dy * dy + dz * dz);
    if (elen > bbox_diag * 0.35) return 0;

    double best_x = 0, best_y = 0, best_z = 0, best_t = 0.5, best_err = 1e300;
    int got = 0;

    if (bu && !bv) {
        best_x = pu[0]; best_y = pu[1]; best_z = pu[2]; best_t = 0.0;
        best_err = q_eval(&q, best_x, best_y, best_z); got = 1;
    } else if (!bu && bv) {
        best_x = pv[0]; best_y = pv[1]; best_z = pv[2]; best_t = 1.0;
        best_err = q_eval(&q, best_x, best_y, best_z); got = 1;
    } else if (su && !sv) {
        best_x = pu[0]; best_y = pu[1]; best_z = pu[2]; best_t = 0.0;
        best_err = q_eval(&q, best_x, best_y, best_z); got = 1;
    } else if (!su && sv) {
        best_x = pv[0]; best_y = pv[1]; best_z = pv[2]; best_t = 1.0;
        best_err = q_eval(&q, best_x, best_y, best_z); got = 1;
    } else {
        /* Try endpoints + midpoint */
        double cands[3][4] = {
            {pu[0], pu[1], pu[2], 0.0},
            {pv[0], pv[1], pv[2], 1.0},
            {0.5 * (pu[0] + pv[0]), 0.5 * (pu[1] + pv[1]), 0.5 * (pu[2] + pv[2]), 0.5},
        };
        for (int k = 0; k < 3; k++) {
            double e = q_eval(&q, cands[k][0], cands[k][1], cands[k][2]);
            if (e < best_err) {
                best_err = e; best_x = cands[k][0]; best_y = cands[k][1]; best_z = cands[k][2];
                best_t = cands[k][3]; got = 1;
            }
        }
        /* For pure interior-interior (no border/seam), also test solved QEM point if close to segment */
        if (!bu && !bv && !su && !sv) {
            double sx, sy, sz;
            if (q_solve(&q, &sx, &sy, &sz)) {
                double midx = 0.5 * (pu[0] + pv[0]), midy = 0.5 * (pu[1] + pv[1]), midz = 0.5 * (pu[2] + pv[2]);
                double dmid = sqrt((sx - midx) * (sx - midx) + (sy - midy) * (sy - midy) + (sz - midz) * (sz - midz));
                if (dmid <= fmax(elen * 1.25, bbox_diag * 0.02)) {
                    double e = q_eval(&q, sx, sy, sz);
                    if (e < best_err) {
                        double len2 = dx * dx + dy * dy + dz * dz;
                        double t = (len2 > 1e-18)
                            ? ((sx - pu[0]) * dx + (sy - pu[1]) * dy + (sz - pu[2]) * dz) / len2
                            : 0.5;
                        if (t < 0.0) t = 0.0;
                        if (t > 1.0) t = 1.0;
                        best_err = e; best_x = sx; best_y = sy; best_z = sz; best_t = t; got = 1;
                    }
                }
            }
        }
    }

    if (!got || !isfinite(best_err)) return 0;

    /* Penalty for collapsing seam/border vertices so silhouette & UV islands stay sharp */
    if (bu && bv) best_err += elen * elen * 100.0;
    else if (su && sv) best_err += elen * elen * 12.0;

    /* Tiny bias against long degenerate edges */
    best_err += elen * elen * 1e-5;
    if (best_err < 0.0) best_err = 0.0;

    out_p[0] = best_x; out_p[1] = best_y; out_p[2] = best_z;
    *out_t = best_t;
    *out_err = best_err;
    (void)ver; (void)uv0; (void)norm; (void)tris; (void)g_tris;
    return 1;
}

/*
 * Check that all triangles incident to gu or gv that survive collapse satisfy:
 *  - non-degenerate area
 *  - normal flip <= 60 deg (dot >= 0.5)
 *  - no duplicate vertex pairs (link condition)
 *  - for attribute vertex mapping: every attr vertex in gu on surviving tris shares an
 *    edge in some collapsing tri with the matching attr vertex in gv, or if both share
 *    a seam we disallow collapsing incompatible UV/normal attribute splits.
 */
static int check_and_map_collapse(
    int32_t gu, int32_t gv, const double new_p[3],
    const double *pos, const int32_t *gvid_of,
    const float *norm, const float *uv0, int has_uv,
    const Tri *tris, const TriList *g_tris,
    const int8_t *is_uv_seam, const int8_t *is_norm_seam
) {
    /* First, verify geometric link condition via simple shared-neighbor count on alive tris */
    int32_t common_buf[128];
    int n_common = 0;
    int shared_edge_tris = 0;

    /* Collect neighbors of gu */
    int32_t nbu[128]; int n_nbu = 0;
    for (int i = 0; i < g_tris[gu].count; i++) {
        int32_t ti = g_tris[gu].tris[i];
        const Tri *t = &tris[ti];
        if (!t->alive) continue;
        int32_t gs[3] = {t->ga, t->gb, t->gc};
        int has_gv = (gs[0] == gv || gs[1] == gv || gs[2] == gv);
        if (has_gv) shared_edge_tris++;
        for (int k = 0; k < 3; k++) {
            int32_t x = gs[k];
            if (x == gu || x == gv) continue;
            int found = 0;
            for (int j = 0; j < n_nbu; j++) if (nbu[j] == x) { found = 1; break; }
            if (!found && n_nbu < 128) nbu[n_nbu++] = x;
        }
    }
    if (shared_edge_tris == 0 || shared_edge_tris > 2) return 0; /* non-manifold edge */

    for (int i = 0; i < g_tris[gv].count; i++) {
        int32_t ti = g_tris[gv].tris[i];
        const Tri *t = &tris[ti];
        if (!t->alive) continue;
        int32_t gs[3] = {t->ga, t->gb, t->gc};
        for (int k = 0; k < 3; k++) {
            int32_t x = gs[k];
            if (x == gu || x == gv) continue;
            int in_u = 0;
            for (int j = 0; j < n_nbu; j++) if (nbu[j] == x) { in_u = 1; break; }
            if (!in_u) continue;
            int in_c = 0;
            for (int j = 0; j < n_common; j++) if (common_buf[j] == x) { in_c = 1; break; }
            if (!in_c && n_common < 128) common_buf[n_common++] = x;
        }
    }
    if (n_common != shared_edge_tris) return 0; /* Link condition failed: would pinch or fold manifold */

    /* Normal flip + aspect check on surviving triangles of gu and gv */
    for (int pass = 0; pass < 2; pass++) {
        int32_t g = pass == 0 ? gu : gv;
        for (int i = 0; i < g_tris[g].count; i++) {
            int32_t ti = g_tris[g].tris[i];
            const Tri *t = &tris[ti];
            if (!t->alive) continue;
            int32_t gs[3] = {t->ga, t->gb, t->gc};
            /* Skip collapsing triangles containing both gu and gv */
            int has_u = (gs[0] == gu || gs[1] == gu || gs[2] == gu);
            int has_v = (gs[0] == gv || gs[1] == gv || gs[2] == gv);
            if (has_u && has_v) continue;

            double pts[3][3];
            for (int k = 0; k < 3; k++) {
                if (gs[k] == gu || gs[k] == gv) {
                    pts[k][0] = new_p[0]; pts[k][1] = new_p[1]; pts[k][2] = new_p[2];
                } else {
                    pts[k][0] = pos[3 * gs[k]]; pts[k][1] = pos[3 * gs[k] + 1]; pts[k][2] = pos[3 * gs[k] + 2];
                }
            }
            double nnx, nny, nnz, area2;
            if (!tri_normal(pts[0], pts[1], pts[2], &nnx, &nny, &nnz, &area2)) return 0;
            double dot = nnx * t->nx + nny * t->ny + nnz * t->nz;
            if (dot < 0.5) return 0; /* Reject flips > 60 degrees */
        }
    }

    /* Attribute compatibility on UV/normal seams:
       Check attribute vertices on collapsing triangles (gu, gv): each attr vertex of gu
       must map cleanly to a unique attr vertex of gv, and if both are seam vertices their
       UV distance must be modest (avoid collapsing across UV island cuts!). */
    if (has_uv || is_uv_seam[gu] || is_norm_seam[gu]) {
        /* Reject if gu and gv have multiple distinct attribute mappings across the edge */
        int32_t map_u[8], map_v[8];
        int nmap = 0;
        for (int i = 0; i < g_tris[gu].count; i++) {
            const Tri *t = &tris[g_tris[gu].tris[i]];
            if (!t->alive) continue;
            int32_t vs[3] = {t->a, t->b, t->c};
            int32_t gs[3] = {t->ga, t->gb, t->gc};
            int iu = -1, iv = -1;
            for (int k = 0; k < 3; k++) {
                if (gs[k] == gu) iu = vs[k];
                if (gs[k] == gv) iv = vs[k];
            }
            if (iu < 0 || iv < 0) continue;
            int dup = 0;
            for (int j = 0; j < nmap; j++) {
                if (map_u[j] == iu) {
                    if (map_v[j] != iv) return 0; /* ambiguous UV split across edge */
                    dup = 1; break;
                }
            }
            if (!dup) {
                if (nmap >= 8) return 0;
                map_u[nmap] = iu; map_v[nmap] = iv; nmap++;
            }
            /* Prevent huge UV smear across UV islands */
            if (has_uv) {
                float du = uv0[2 * iu] - uv0[2 * iv];
                float dv = uv0[2 * iu + 1] - uv0[2 * iv + 1];
                if (du * du + dv * dv > 0.20f * 0.20f) return 0;
            }
            /* Preserve sharp normal creases > 45 deg when collapsing seam->seam */
            if (is_norm_seam[gu] && is_norm_seam[gv]) {
                double d = norm[3 * iu] * norm[3 * iv] + norm[3 * iu + 1] * norm[3 * iv + 1] + norm[3 * iu + 2] * norm[3 * iv + 2];
                if (d < 0.7071) return 0;
            }
        }
        /* Ensure every attr vertex of gu used on ANY surviving tri appears in map_u */
        for (int i = 0; i < g_tris[gu].count; i++) {
            const Tri *t = &tris[g_tris[gu].tris[i]];
            if (!t->alive) continue;
            int32_t vs[3] = {t->a, t->b, t->c};
            int32_t gs[3] = {t->ga, t->gb, t->gc};
            int has_v = (gs[0] == gv || gs[1] == gv || gs[2] == gv);
            if (has_v) continue;
            for (int k = 0; k < 3; k++) {
                if (gs[k] == gu) {
                    int ok = 0;
                    for (int j = 0; j < nmap; j++) if (map_u[j] == vs[k]) { ok = 1; break; }
                    if (!ok) return 0; /* gu has an unmapped UV/normal seam wing */
                }
            }
        }
    }
    (void)gvid_of;
    return 1;
}

/*
 * Main C entry point called via ctypes from decimate_static_meshes.py.
 *
 * Inputs:
 *   vc           - vertex count
 *   pos_f32      - float[vc*3]
 *   norm_f32     - float[vc*3]
 *   tan_f32      - float[vc*4] or NULL
 *   uv0_f32      - float[vc*2] or NULL
 *   ic           - index count (multiple of 3)
 *   idx_u32      - uint32_t[ic]
 *   target_tris  - target triangle count
 *
 * Outputs (pre-allocated by caller with capacity >= vc / >= ic):
 *   out_pos, out_norm, out_tan (if tan_f32 != NULL), out_uv0 (if uv0_f32 != NULL),
 *   out_idx, out_vc, out_ic.
 *
 * Returns 0 on success.
 */
int qem_decimate(
    int32_t vc,
    const float *pos_f32,
    const float *norm_f32,
    const float *tan_f32,
    const float *uv0_f32,
    int32_t ic,
    const uint32_t *idx_u32,
    int32_t target_tris,
    float *out_pos,
    float *out_norm,
    float *out_tan,
    float *out_uv0,
    uint32_t *out_idx,
    int32_t *out_vc,
    int32_t *out_ic
) {
    int32_t ntris = ic / 3;
    if (vc <= 0 || ntris <= 0 || target_tris >= ntris) {
        memcpy(out_pos, pos_f32, (size_t)vc * 3 * sizeof(float));
        memcpy(out_norm, norm_f32, (size_t)vc * 3 * sizeof(float));
        if (tan_f32 && out_tan) memcpy(out_tan, tan_f32, (size_t)vc * 4 * sizeof(float));
        if (uv0_f32 && out_uv0) memcpy(out_uv0, uv0_f32, (size_t)vc * 2 * sizeof(float));
        memcpy(out_idx, idx_u32, (size_t)ic * sizeof(uint32_t));
        *out_vc = vc;
        *out_ic = ic;
        return 0;
    }

    /* 1. Compute bounding box and weld coincident positions into gvid groups */
    double bmin[3] = {1e30, 1e30, 1e30}, bmax[3] = {-1e30, -1e30, -1e30};
    for (int32_t i = 0; i < vc; i++) {
        for (int c = 0; c < 3; c++) {
            double p = pos_f32[3 * i + c];
            if (p < bmin[c]) bmin[c] = p;
            if (p > bmax[c]) bmax[c] = p;
        }
    }
    double dx = bmax[0] - bmin[0], dy = bmax[1] - bmin[1], dz = bmax[2] - bmin[2];
    double diag = sqrt(dx * dx + dy * dy + dz * dz);
    if (diag < 1e-6) diag = 1.0;
    double eps = diag * 1e-5;
    double inv_eps = 1.0 / eps;

    int32_t pcap = 16;
    while (pcap < vc * 4) pcap <<= 1;
    PosSlot *ptab = (PosSlot *)calloc((size_t)pcap, sizeof(PosSlot));
    int32_t *gvid_of = (int32_t *)malloc((size_t)vc * sizeof(int32_t));
    double *gpos = (double *)calloc((size_t)vc * 3, sizeof(double));
    int32_t *gcount = (int32_t *)calloc((size_t)vc, sizeof(int32_t));
    int32_t ngv = 0;

    for (int32_t i = 0; i < vc; i++) {
        int32_t ix = (int32_t)llround((pos_f32[3 * i] - bmin[0]) * inv_eps);
        int32_t iy = (int32_t)llround((pos_f32[3 * i + 1] - bmin[1]) * inv_eps);
        int32_t iz = (int32_t)llround((pos_f32[3 * i + 2] - bmin[2]) * inv_eps);
        uint64_t h = hash_pos(ix, iy, iz) & (uint64_t)(pcap - 1);
        int32_t g = -1;
        while (ptab[h].used) {
            if (ptab[h].ix == ix && ptab[h].iy == iy && ptab[h].iz == iz) {
                g = ptab[h].gvid;
                break;
            }
            h = (h + 1) & (uint64_t)(pcap - 1);
        }
        if (g < 0) {
            g = ngv++;
            ptab[h].used = 1; ptab[h].ix = ix; ptab[h].iy = iy; ptab[h].iz = iz; ptab[h].gvid = g;
        }
        gvid_of[i] = g;
        gpos[3 * g] += pos_f32[3 * i];
        gpos[3 * g + 1] += pos_f32[3 * i + 1];
        gpos[3 * g + 2] += pos_f32[3 * i + 2];
        gcount[g]++;
    }
    free(ptab);
    for (int32_t g = 0; g < ngv; g++) {
        double inv = 1.0 / (double)gcount[g];
        gpos[3 * g] *= inv; gpos[3 * g + 1] *= inv; gpos[3 * g + 2] *= inv;
    }

    /* Detect UV & normal seams (multiple attribute verts welded to same gvid) */
    int8_t *is_uv_seam = (int8_t *)calloc((size_t)ngv, 1);
    int8_t *is_norm_seam = (int8_t *)calloc((size_t)ngv, 1);
    int32_t *first_attr = (int32_t *)malloc((size_t)ngv * sizeof(int32_t));
    for (int32_t g = 0; g < ngv; g++) first_attr[g] = -1;
    for (int32_t i = 0; i < vc; i++) {
        int32_t g = gvid_of[i];
        if (first_attr[g] < 0) {
            first_attr[g] = i;
        } else {
            int32_t f = first_attr[g];
            if (uv0_f32) {
                float du = uv0_f32[2 * i] - uv0_f32[2 * f];
                float dv = uv0_f32[2 * i + 1] - uv0_f32[2 * f + 1];
                if (du * du + dv * dv > 1e-6f) is_uv_seam[g] = 1;
            }
            double dn = norm_f32[3 * i] * norm_f32[3 * f]
                      + norm_f32[3 * i + 1] * norm_f32[3 * f + 1]
                      + norm_f32[3 * i + 2] * norm_f32[3 * f + 2];
            if (dn < 0.85) is_norm_seam[g] = 1;
        }
    }
    free(first_attr);
    free(gcount);

    /* Copy mutable attribute buffers */
    float *cur_norm = (float *)malloc((size_t)vc * 3 * sizeof(float));
    float *cur_tan = tan_f32 ? (float *)malloc((size_t)vc * 4 * sizeof(float)) : NULL;
    float *cur_uv = uv0_f32 ? (float *)malloc((size_t)vc * 2 * sizeof(float)) : NULL;
    memcpy(cur_norm, norm_f32, (size_t)vc * 3 * sizeof(float));
    if (cur_tan) memcpy(cur_tan, tan_f32, (size_t)vc * 4 * sizeof(float));
    if (cur_uv) memcpy(cur_uv, uv0_f32, (size_t)vc * 2 * sizeof(float));

    /* 2. Build triangles, adjacency, and edge incidence */
    Tri *tris = (Tri *)malloc((size_t)ntris * sizeof(Tri));
    TriList *g_tris = (TriList *)calloc((size_t)ngv, sizeof(TriList));
    Quadric *quads = (Quadric *)calloc((size_t)ngv, sizeof(Quadric));
    int32_t alive_tris = 0;

    int32_t ecap = 16;
    while (ecap < ntris * 6) ecap <<= 1;
    EdgeSlot *etab = (EdgeSlot *)calloc((size_t)ecap, sizeof(EdgeSlot));

    for (int32_t t = 0; t < ntris; t++) {
        int32_t a = (int32_t)idx_u32[3 * t];
        int32_t b = (int32_t)idx_u32[3 * t + 1];
        int32_t c = (int32_t)idx_u32[3 * t + 2];
        int32_t ga = gvid_of[a], gb = gvid_of[b], gc = gvid_of[c];
        tris[t].a = a; tris[t].b = b; tris[t].c = c;
        tris[t].ga = ga; tris[t].gb = gb; tris[t].gc = gc;
        if (ga == gb || gb == gc || gc == ga) {
            tris[t].alive = 0;
            continue;
        }
        double nx, ny, nz, area2;
        if (!tri_normal(&gpos[3 * ga], &gpos[3 * gb], &gpos[3 * gc], &nx, &ny, &nz, &area2)) {
            tris[t].alive = 0;
            continue;
        }
        tris[t].nx = nx; tris[t].ny = ny; tris[t].nz = nz;
        tris[t].alive = 1;
        alive_tris++;

        double d = -(nx * gpos[3 * ga] + ny * gpos[3 * ga + 1] + nz * gpos[3 * ga + 2]);
        double w = fmax(area2 * 0.5, 1e-8);
        q_add_plane(&quads[ga], nx, ny, nz, d, w);
        q_add_plane(&quads[gb], nx, ny, nz, d, w);
        q_add_plane(&quads[gc], nx, ny, nz, d, w);

        tl_push(&g_tris[ga], t);
        tl_push(&g_tris[gb], t);
        tl_push(&g_tris[gc], t);

        int32_t es[3][2] = {{ga, gb}, {gb, gc}, {gc, ga}};
        for (int k = 0; k < 3; k++) {
            uint64_t key = edge_key(es[k][0], es[k][1]);
            uint64_t h = hash64(key) & (uint64_t)(ecap - 1);
            while (etab[h].used && etab[h].key != key) h = (h + 1) & (uint64_t)(ecap - 1);
            etab[h].used = 1; etab[h].key = key; etab[h].count++;
        }
    }

    /* Mark open-border vertices and add strong perpendicular boundary-plane quadrics */
    int8_t *is_border = (int8_t *)calloc((size_t)ngv, 1);
    for (int32_t t = 0; t < ntris; t++) {
        if (!tris[t].alive) continue;
        int32_t es[3][2] = {
            {tris[t].ga, tris[t].gb},
            {tris[t].gb, tris[t].gc},
            {tris[t].gc, tris[t].ga},
        };
        for (int k = 0; k < 3; k++) {
            int32_t u = es[k][0], v = es[k][1];
            uint64_t key = edge_key(u, v);
            uint64_t h = hash64(key) & (uint64_t)(ecap - 1);
            while (etab[h].used && etab[h].key != key) h = (h + 1) & (uint64_t)(ecap - 1);
            if (etab[h].count == 1) {
                is_border[u] = 1;
                is_border[v] = 1;
                double ex = gpos[3 * v] - gpos[3 * u];
                double ey = gpos[3 * v + 1] - gpos[3 * u + 1];
                double ez = gpos[3 * v + 2] - gpos[3 * u + 2];
                double elen = sqrt(ex * ex + ey * ey + ez * ez);
                double pnx = ey * tris[t].nz - ez * tris[t].ny;
                double pny = ez * tris[t].nx - ex * tris[t].nz;
                double pnz = ex * tris[t].ny - ey * tris[t].nx;
                double plen = sqrt(pnx * pnx + pny * pny + pnz * pnz);
                if (plen > 1e-12) {
                    pnx /= plen; pny /= plen; pnz /= plen;
                    double pd = -(pnx * gpos[3 * u] + pny * gpos[3 * u + 1] + pnz * gpos[3 * u + 2]);
                    double bw = fmax(elen * elen, 1e-6) * 200.0;
                    q_add_plane(&quads[u], pnx, pny, pnz, pd, bw);
                    q_add_plane(&quads[v], pnx, pny, pnz, pd, bw);
                }
            }
        }
    }
    free(etab);

    /* 3. Seed min-heap with all unique geometric edges */
    int32_t *ver = (int32_t *)calloc((size_t)ngv, sizeof(int32_t));
    MinHeap heap = {NULL, 0, 0};

    int32_t scap = 16;
    while (scap < ntris * 6) scap <<= 1;
    EdgeSlot *seen = (EdgeSlot *)calloc((size_t)scap, sizeof(EdgeSlot));

    for (int32_t t = 0; t < ntris; t++) {
        if (!tris[t].alive) continue;
        int32_t vs[3] = {tris[t].a, tris[t].b, tris[t].c};
        int32_t gs[3] = {tris[t].ga, tris[t].gb, tris[t].gc};
        int pairs[3][2] = {{0, 1}, {1, 2}, {2, 0}};
        for (int k = 0; k < 3; k++) {
            int32_t u = vs[pairs[k][0]], v = vs[pairs[k][1]];
            int32_t gu = gs[pairs[k][0]], gv = gs[pairs[k][1]];
            if (gu > gv) { int32_t tg = gu; gu = gv; gv = tg; int32_t tu = u; u = v; v = tu; }
            uint64_t key = edge_key(gu, gv);
            uint64_t h = hash64(key) & (uint64_t)(scap - 1);
            while (seen[h].used && seen[h].key != key) h = (h + 1) & (uint64_t)(scap - 1);
            if (seen[h].used) continue;
            seen[h].used = 1; seen[h].key = key;
            double np[3], tt, err;
            if (compute_best_target(u, v, gpos, ver, is_border, is_uv_seam, is_norm_seam,
                                    cur_uv, cur_norm, gvid_of, quads, tris, g_tris, diag,
                                    np, &tt, &err)) {
                HeapItem it = {gu, gv, ver[gu], ver[gv], err};
                heap_push(&heap, it);
            }
        }
    }
    free(seen);

    /* Keep representative attribute vertex per gvid for re-pushing edges */
    int32_t *rep_attr = (int32_t *)malloc((size_t)ngv * sizeof(int32_t));
    for (int32_t g = 0; g < ngv; g++) rep_attr[g] = -1;
    for (int32_t i = 0; i < vc; i++) if (rep_attr[gvid_of[i]] < 0) rep_attr[gvid_of[i]] = i;

    /* 4. Main collapse loop */
    int32_t max_iters = ntris * 4;
    int32_t iters = 0;
    while (alive_tris > target_tris && heap.size > 0 && iters++ < max_iters) {
        HeapItem it = heap_pop(&heap);
        int32_t gu = it.u, gv = it.v;
        if (ver[gu] != it.ver_u || ver[gv] != it.ver_v) continue;
        if (g_tris[gu].count == 0 || g_tris[gv].count == 0) continue;

        int32_t u = rep_attr[gu], v = rep_attr[gv];
        if (u < 0 || v < 0) continue;

        double new_p[3], blend_t, err_check;
        if (!compute_best_target(u, v, gpos, ver, is_border, is_uv_seam, is_norm_seam,
                                 cur_uv, cur_norm, gvid_of, quads, tris, g_tris, diag,
                                 new_p, &blend_t, &err_check)) {
            continue;
        }
        if (!check_and_map_collapse(gu, gv, new_p, gpos, gvid_of, cur_norm, cur_uv, cur_uv != NULL,
                                    tris, g_tris, is_uv_seam, is_norm_seam)) {
            continue;
        }

        /* Build attr vertex map u_attr -> v_attr across collapsing triangles */
        int32_t map_u[16], map_v[16];
        int nmap = 0;
        for (int i = 0; i < g_tris[gu].count; i++) {
            Tri *t = &tris[g_tris[gu].tris[i]];
            if (!t->alive) continue;
            int32_t vs[3] = {t->a, t->b, t->c};
            int32_t gs[3] = {t->ga, t->gb, t->gc};
            int32_t iu = -1, iv = -1;
            for (int k = 0; k < 3; k++) {
                if (gs[k] == gu) iu = vs[k];
                if (gs[k] == gv) iv = vs[k];
            }
            if (iu < 0 || iv < 0) continue;
            int dup = 0;
            for (int j = 0; j < nmap; j++) if (map_u[j] == iu) { dup = 1; break; }
            if (!dup && nmap < 16) { map_u[nmap] = iu; map_v[nmap] = iv; nmap++; }
        }
        if (nmap == 0) continue;

        /* Blend surviving attribute vertices into gv's mapped attribute vertices */
        float ft = (float)blend_t, omt = 1.0f - ft;
        for (int j = 0; j < nmap; j++) {
            int32_t iu = map_u[j], iv = map_v[j];
            float nx = cur_norm[3 * iu] * omt + cur_norm[3 * iv] * ft;
            float ny = cur_norm[3 * iu + 1] * omt + cur_norm[3 * iv + 1] * ft;
            float nz = cur_norm[3 * iu + 2] * omt + cur_norm[3 * iv + 2] * ft;
            float nl = sqrtf(nx * nx + ny * ny + nz * nz);
            if (nl > 1e-6f) { cur_norm[3 * iv] = nx / nl; cur_norm[3 * iv + 1] = ny / nl; cur_norm[3 * iv + 2] = nz / nl; }
            if (cur_tan) {
                float tx = cur_tan[4 * iu] * omt + cur_tan[4 * iv] * ft;
                float ty = cur_tan[4 * iu + 1] * omt + cur_tan[4 * iv + 1] * ft;
                float tz = cur_tan[4 * iu + 2] * omt + cur_tan[4 * iv + 2] * ft;
                float tl = sqrtf(tx * tx + ty * ty + tz * tz);
                if (tl > 1e-6f) { cur_tan[4 * iv] = tx / tl; cur_tan[4 * iv + 1] = ty / tl; cur_tan[4 * iv + 2] = tz / tl; }
            }
            if (cur_uv) {
                cur_uv[2 * iv] = cur_uv[2 * iu] * omt + cur_uv[2 * iv] * ft;
                cur_uv[2 * iv + 1] = cur_uv[2 * iu + 1] * omt + cur_uv[2 * iv + 1] * ft;
            }
        }

        /* Merge gu into gv */
        gpos[3 * gv] = new_p[0]; gpos[3 * gv + 1] = new_p[1]; gpos[3 * gv + 2] = new_p[2];
        Quadric nq;
        q_add(&nq, &quads[gu], &quads[gv]);
        quads[gv] = nq;
        is_border[gv] = (int8_t)(is_border[gv] | is_border[gu]);
        is_uv_seam[gv] = (int8_t)(is_uv_seam[gv] | is_uv_seam[gu]);
        is_norm_seam[gv] = (int8_t)(is_norm_seam[gv] | is_norm_seam[gu]);
        ver[gu]++;
        ver[gv]++;

        /* Copy gu's triangle list so we can mutate g_tris[gu] and g_tris[gv] safely */
        int n_gu = g_tris[gu].count;
        int32_t *gu_copy = (int32_t *)malloc((size_t)n_gu * sizeof(int32_t));
        memcpy(gu_copy, g_tris[gu].tris, (size_t)n_gu * sizeof(int32_t));
        g_tris[gu].count = 0;

        for (int i = 0; i < n_gu; i++) {
            int32_t ti = gu_copy[i];
            Tri *t = &tris[ti];
            if (!t->alive) continue;
            int has_v = (t->ga == gv || t->gb == gv || t->gc == gv);
            if (has_v) {
                t->alive = 0;
                alive_tris--;
                tl_remove(&g_tris[t->ga], ti);
                tl_remove(&g_tris[t->gb], ti);
                tl_remove(&g_tris[t->gc], ti);
            } else {
                int32_t *vp[3] = {&t->a, &t->b, &t->c};
                int32_t *gp[3] = {&t->ga, &t->gb, &t->gc};
                for (int k = 0; k < 3; k++) {
                    if (*gp[k] == gu) {
                        *gp[k] = gv;
                        for (int j = 0; j < nmap; j++) {
                            if (map_u[j] == *vp[k]) { *vp[k] = map_v[j]; break; }
                        }
                    }
                }
                tl_push(&g_tris[gv], ti);
            }
        }
        free(gu_copy);

        /* Recompute normals on gv's surviving triangles and gather neighboring gv's */
        int32_t nb[128]; int n_nb = 0;
        for (int i = 0; i < g_tris[gv].count; i++) {
            int32_t ti = g_tris[gv].tris[i];
            Tri *t = &tris[ti];
            if (!t->alive) continue;
            double nx, ny, nz, a2;
            if (tri_normal(&gpos[3 * t->ga], &gpos[3 * t->gb], &gpos[3 * t->gc], &nx, &ny, &nz, &a2)) {
                t->nx = nx; t->ny = ny; t->nz = nz;
            }
            int32_t gs[3] = {t->ga, t->gb, t->gc};
            for (int k = 0; k < 3; k++) {
                if (gs[k] == gv) continue;
                int f = 0;
                for (int j = 0; j < n_nb; j++) if (nb[j] == gs[k]) { f = 1; break; }
                if (!f && n_nb < 128) nb[n_nb++] = gs[k];
            }
        }

        /* Re-push affected edges */
        for (int j = 0; j < n_nb; j++) {
            int32_t gn = nb[j];
            if (g_tris[gn].count == 0) continue;
            double np[3], tt, err;
            int32_t a = rep_attr[gv], b = rep_attr[gn];
            if (a < 0 || b < 0) continue;
            if (compute_best_target(a, b, gpos, ver, is_border, is_uv_seam, is_norm_seam,
                                    cur_uv, cur_norm, gvid_of, quads, tris, g_tris, diag,
                                    np, &tt, &err)) {
                HeapItem nit = {gv, gn, ver[gv], ver[gn], err};
                heap_push(&heap, nit);
            }
        }
    }

    /* 5. Compact surviving vertices & indices */
    int32_t *remap = (int32_t *)malloc((size_t)vc * sizeof(int32_t));
    for (int32_t i = 0; i < vc; i++) remap[i] = -1;
    int32_t new_vc = 0, new_ic = 0;

    for (int32_t t = 0; t < ntris; t++) {
        if (!tris[t].alive) continue;
        int32_t vs[3] = {tris[t].a, tris[t].b, tris[t].c};
        if (vs[0] == vs[1] || vs[1] == vs[2] || vs[2] == vs[0]) continue;
        for (int k = 0; k < 3; k++) {
            int32_t v = vs[k];
            if (remap[v] < 0) {
                int32_t nv = new_vc++;
                remap[v] = nv;
                int32_t g = gvid_of[v];
                out_pos[3 * nv]     = (float)gpos[3 * g];
                out_pos[3 * nv + 1] = (float)gpos[3 * g + 1];
                out_pos[3 * nv + 2] = (float)gpos[3 * g + 2];
                out_norm[3 * nv]     = cur_norm[3 * v];
                out_norm[3 * nv + 1] = cur_norm[3 * v + 1];
                out_norm[3 * nv + 2] = cur_norm[3 * v + 2];
                if (cur_tan && out_tan) {
                    out_tan[4 * nv]     = cur_tan[4 * v];
                    out_tan[4 * nv + 1] = cur_tan[4 * v + 1];
                    out_tan[4 * nv + 2] = cur_tan[4 * v + 2];
                    out_tan[4 * nv + 3] = cur_tan[4 * v + 3];
                }
                if (cur_uv && out_uv0) {
                    out_uv0[2 * nv]     = cur_uv[2 * v];
                    out_uv0[2 * nv + 1] = cur_uv[2 * v + 1];
                }
            }
            out_idx[new_ic++] = (uint32_t)remap[v];
        }
    }

    *out_vc = new_vc;
    *out_ic = new_ic;

    /* Cleanup */
    free(remap);
    free(rep_attr);
    free(heap.data);
    free(ver);
    free(is_border);
    for (int32_t g = 0; g < ngv; g++) free(g_tris[g].tris);
    free(g_tris);
    free(quads);
    free(tris);
    free(cur_uv);
    free(cur_tan);
    free(cur_norm);
    free(is_norm_seam);
    free(is_uv_seam);
    free(gpos);
    free(gvid_of);
    return 0;
}
