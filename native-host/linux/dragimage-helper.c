#define _GNU_SOURCE
#include <errno.h>
#include <glib.h>
#include <glib/gstdio.h>
#include <gtk/gtk.h>
#include <json-glib/json-glib.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

#define MAX_MESSAGE_BYTES (40 * 1024 * 1024)

typedef struct ShelfItem ShelfItem;
typedef struct BgJob BgJob;
// Manual watermark box [x, y, w, h] in EXIF-oriented original pixel coords
typedef int WmRegion[4];

struct BgJob {
    char *id;
    char *input_path;
    char *output_path;
    char *bg_mode;
    char *enhance_mode;
    char *wm_mode;
    char *out_format;
    GArray *regions; /* WmRegion, owned copy */
    volatile int cancelled;
    ShelfItem *item;
    struct BgJob *next;
};

struct ShelfItem {
    char *original_path;
    char *file_path;
    char *active_bg;
    char *active_enhance;
    char *active_wm;
    char *active_format;
    GArray *regions; /* WmRegion, EXIF-oriented original pixel coords */
    char *preview_path; /* PNG thumbnail source when file_path is an SVG */
    GHashTable *cached_outputs;
    GHashTable *cached_previews;
    BgJob *active_job;
    int disposed;

    GtkWidget *card_box;
    GtkWidget *image_widget;
    GtkWidget *name_label;
    GtkWidget *badge_label;
    GtkWidget *progress_bar;
    GtkWidget *progress_label;
};

typedef struct {
    int ok;
    char *output_path;
    char *preview_path;
    char *error_msg;
    char *engine;
    char *stage;
    int pct;
    ShelfItem *item;
    BgJob *job;
} JobUiUpdate;

static pthread_mutex_t g_stdout_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_mutex_t g_queue_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t g_queue_cond = PTHREAD_COND_INITIALIZER;

static int g_has_display = 0;
static GMainLoop *g_headless_loop = NULL;
static volatile int g_shutting_down = 0;

static char g_current_bg_mode[32] = "original";
static char g_current_enhance_mode[16] = "off";
static char g_current_wm_mode[8] = "off";
static char g_current_out_format[8] = "png";

static BgJob *g_job_head = NULL;
static BgJob *g_job_tail = NULL;
static int g_worker_thread_started = 0;
static pthread_t g_worker_thread;
static GPid g_py_pid = 0;
static int g_py_stdin_fd = -1;
static FILE *g_py_stdout_fp = NULL;

static GtkWidget *g_window = NULL;
static GtkWidget *g_count_label = NULL;
static GtkWidget *g_footer_label = NULL;
static GtkWidget *g_empty_label = NULL;
static GtkWidget *g_flow_box = NULL;
static GtkWidget *g_drag_all_btn = NULL;
static GtkWidget *g_clear_btn = NULL;
static GtkWidget *g_bg_btns[3] = {NULL, NULL, NULL};
static GtkWidget *g_enh_btns[4] = {NULL, NULL, NULL, NULL};
static GtkWidget *g_wm_btns[2] = {NULL, NULL};
static GtkWidget *g_fmt_btns[2] = {NULL, NULL};
static GPtrArray *g_items = NULL;
static int g_updating_mode_ui = 0;

static void start_processing(ShelfItem *item, const char *target_bg, const char *target_enh,
                             const char *target_wm, const char *target_fmt, GArray *regions);
static void remove_shelf_item(ShelfItem *item);
static void clear_shelf_items(void);
static void update_shelf_chrome(void);

static const char *normalize_bg_mode(const char *mode) {
    if (!mode) return "original";
    if (g_ascii_strcasecmp(mode, "white") == 0) return "white";
    if (g_ascii_strcasecmp(mode, "transparent") == 0) return "transparent";
    return "original";
}

static const char *normalize_enhance_mode(const char *mode) {
    if (!mode) return "off";
    if (g_ascii_strcasecmp(mode, "1x") == 0) return "1x";
    if (g_ascii_strcasecmp(mode, "2x") == 0) return "2x";
    if (g_ascii_strcasecmp(mode, "4x") == 0) return "4x";
    return "off";
}

static const char *normalize_watermark_mode(const char *mode) {
    return (mode && g_ascii_strcasecmp(mode, "auto") == 0) ? "auto" : "off";
}

static const char *normalize_output_format(const char *fmt) {
    return (fmt && g_ascii_strcasecmp(fmt, "svg") == 0) ? "svg" : "png";
}

// Deterministic "x,y,w,h;x,y,w,h" so equal regions hit the same cache entry
static char *build_cache_key(const char *bg, const char *enh, const char *wm, const char *fmt, GArray *regions) {
    GString *k = g_string_new(NULL);
    g_string_printf(k, "%s|%s|%s|%s|", bg, enh, wm, fmt);
    for (guint i = 0; regions && i < regions->len; i++) {
        WmRegion *r = &g_array_index(regions, WmRegion, i);
        g_string_append_printf(k, "%s%d,%d,%d,%d", i > 0 ? ";" : "", (*r)[0], (*r)[1], (*r)[2], (*r)[3]);
    }
    return g_string_free(k, FALSE);
}

static void free_bg_job(BgJob *job) {
    g_free(job->id);
    g_free(job->input_path);
    g_free(job->output_path);
    g_free(job->bg_mode);
    g_free(job->enhance_mode);
    g_free(job->wm_mode);
    g_free(job->out_format);
    if (job->regions) g_array_unref(job->regions);
    g_free(job);
}

static int read_exact(int fd, void *buf, size_t count) {
    size_t total = 0;
    uint8_t *ptr = (uint8_t *)buf;
    while (total < count) {
        ssize_t r = read(fd, ptr + total, count - total);
        if (r < 0) {
            if (errno == EINTR) continue;
            return 0;
        }
        if (r == 0) return 0;
        total += (size_t)r;
    }
    return 1;
}

static int write_exact(int fd, const void *buf, size_t count) {
    size_t total = 0;
    const uint8_t *ptr = (const uint8_t *)buf;
    while (total < count) {
        ssize_t w = write(fd, ptr + total, count - total);
        if (w < 0) {
            if (errno == EINTR) continue;
            return 0;
        }
        total += (size_t)w;
    }
    return 1;
}

static void send_json_builder(JsonBuilder *builder) {
    JsonGenerator *gen = json_generator_new();
    JsonNode *root = json_builder_get_root(builder);
    json_generator_set_root(gen, root);
    gsize len = 0;
    gchar *json_str = json_generator_to_data(gen, &len);

    uint32_t le_len = GUINT32_TO_LE((uint32_t)len);
    pthread_mutex_lock(&g_stdout_lock);
    write_exact(STDOUT_FILENO, &le_len, 4);
    write_exact(STDOUT_FILENO, json_str, len);
    pthread_mutex_unlock(&g_stdout_lock);

    g_free(json_str);
    json_node_unref(root);
    g_object_unref(gen);
}

static char *find_python_executable(void) {
    const char *env_py = g_getenv("DRAGIMAGE_PYTHON");
    if (env_py && *env_py && g_file_test(env_py, G_FILE_TEST_IS_EXECUTABLE)) {
        return g_strdup(env_py);
    }
    const char *home = g_get_home_dir();
    if (home && *home) {
        char *venv_py = g_build_filename(home, ".dragimage", "venv", "bin", "python3", NULL);
        if (g_file_test(venv_py, G_FILE_TEST_IS_EXECUTABLE)) {
            return venv_py;
        }
        g_free(venv_py);
    }
    char *found = g_find_program_in_path("python3");
    if (found) return found;
    if (g_file_test("/usr/bin/python3", G_FILE_TEST_IS_EXECUTABLE)) {
        return g_strdup("/usr/bin/python3");
    }
    return NULL;
}

static char *find_installer_script(void) {
    char exe_buf[4096];
    ssize_t n = readlink("/proc/self/exe", exe_buf, sizeof(exe_buf) - 1);
    if (n > 0) {
        exe_buf[n] = '\0';
        char *dir = g_path_get_dirname(exe_buf);
        char *same = g_build_filename(dir, "install-linux.sh", NULL);
        g_free(dir);
        if (g_file_test(same, G_FILE_TEST_EXISTS)) {
            return same;
        }
        g_free(same);
    }
    return NULL;
}

static char *find_bg_worker_script(void);

static int g_cached_deps_ready = 0;
static gint64 g_last_ai_check_us = 0;
static char g_cached_py_path[4096] = {0};

static void check_ai_readiness(int force_refresh, int *py_ok_out, int *deps_ok_out) {
    char *py = find_python_executable();
    char *script = find_bg_worker_script();
    int py_ok = (py != NULL);
    if (!py || !script) {
        if (py_ok_out) *py_ok_out = py_ok;
        if (deps_ok_out) *deps_ok_out = 0;
        g_free(py);
        g_free(script);
        return;
    }

    gint64 now = g_get_monotonic_time();
    if (!force_refresh && g_strcmp0(g_cached_py_path, py) == 0 &&
        (g_cached_deps_ready || (now - g_last_ai_check_us) < 15000000)) {
        if (py_ok_out) *py_ok_out = 1;
        if (deps_ok_out) *deps_ok_out = g_cached_deps_ready;
        g_free(py);
        g_free(script);
        return;
    }

    char *argv[] = { py, script, "--check", NULL };
    int exit_status = -1;
    int ok = 0;
    if (g_spawn_sync(NULL, argv, NULL, G_SPAWN_DEFAULT, NULL, NULL, NULL, NULL, &exit_status, NULL)) {
        ok = (exit_status == 0) ? 1 : 0;
    }
    g_snprintf(g_cached_py_path, sizeof(g_cached_py_path), "%s", py);
    g_cached_deps_ready = ok;
    g_last_ai_check_us = g_get_monotonic_time();

    if (py_ok_out) *py_ok_out = 1;
    if (deps_ok_out) *deps_ok_out = ok;
    g_free(py);
    g_free(script);
}

static char *find_bg_worker_script(void) {
    char exe_buf[4096];
    ssize_t n = readlink("/proc/self/exe", exe_buf, sizeof(exe_buf) - 1);
    if (n > 0) {
        exe_buf[n] = '\0';
        char *dir = g_path_get_dirname(exe_buf);
        char *same = g_build_filename(dir, "bg_worker.py", NULL);
        if (g_file_test(same, G_FILE_TEST_EXISTS)) {
            g_free(dir);
            return same;
        }
        g_free(same);
        char *parent = g_path_get_dirname(dir);
        char *up = g_build_filename(parent, "bg_worker.py", NULL);
        g_free(parent);
        g_free(dir);
        if (g_file_test(up, G_FILE_TEST_EXISTS)) {
            return up;
        }
        g_free(up);
    }
    return NULL;
}

static int is_bg_available(void) {
    int py_ok = 0;
    int deps_ok = 0;
    check_ai_readiness(0, &py_ok, &deps_ok);
    return deps_ok;
}

static char *sanitize_filename(const char *raw) {
    const char *input = (raw && *raw) ? raw : "imagen.png";
    const char *slash1 = strrchr(input, '/');
    const char *slash2 = strrchr(input, '\\');
    const char *base = input;
    if (slash1 && slash1 + 1 > base) base = slash1 + 1;
    if (slash2 && slash2 + 1 > base) base = slash2 + 1;
    if (!*base) base = "imagen.png";

    GString *out = g_string_new(NULL);
    for (const unsigned char *p = (const unsigned char *)base; *p; p++) {
        unsigned char c = *p;
        if (c < 0x20 || strchr("<>:\"/\\|?*", c) != NULL) {
            g_string_append_c(out, '_');
        } else {
            g_string_append_c(out, (char)c);
        }
    }
    g_strstrip(out->str);
    if (out->len == 0 || strcmp(out->str, ".") == 0 || strcmp(out->str, "..") == 0) {
        g_string_assign(out, "imagen.png");
    }
    return g_string_free(out, FALSE);
}

static char *stage_file_to_temp(const char *filename, const guchar *bytes, gsize len) {
    if (!bytes || len == 0) return NULL;

    char *root = g_build_filename(g_get_tmp_dir(), "DragImage", NULL);
    g_mkdir_with_parents(root, 0755);

    char sub_name[32];
    g_snprintf(sub_name, sizeof(sub_name), "%08x", g_random_int());
    char *sub = g_build_filename(root, sub_name, NULL);
    g_mkdir_with_parents(sub, 0755);

    char *safe = sanitize_filename(filename);
    char *full_path = g_build_filename(sub, safe, NULL);

    GError *err = NULL;
    gboolean saved = g_file_set_contents(full_path, (const gchar *)bytes, (gssize)len, &err);
    if (err) g_error_free(err);

    g_free(safe);
    g_free(sub);
    g_free(root);

    if (!saved) {
        g_free(full_path);
        return NULL;
    }
    return full_path;
}

static void stop_py_worker(void) {
    if (g_py_stdin_fd >= 0) {
        const char *bye = "{\"cmd\":\"quit\"}\n";
        ssize_t ignored_w = write(g_py_stdin_fd, bye, strlen(bye));
        (void)ignored_w;
        close(g_py_stdin_fd);
        g_py_stdin_fd = -1;
    }
    if (g_py_stdout_fp) {
        fclose(g_py_stdout_fp);
        g_py_stdout_fp = NULL;
    }
    if (g_py_pid != 0) {
        g_spawn_close_pid(g_py_pid);
        g_py_pid = 0;
    }
}

static int ensure_py_worker(char **err_out) {
    if (g_py_stdin_fd >= 0 && g_py_stdout_fp != NULL) {
        return 1;
    }
    stop_py_worker();

    char *py = find_python_executable();
    char *script = find_bg_worker_script();
    if (!py || !script) {
        g_free(py);
        g_free(script);
        *err_out = g_strdup("No se encontro python3 o bg_worker.py");
        return 0;
    }

    char *work_dir = g_path_get_dirname(script);
    char *argv[] = {py, "-u", script, NULL};
    int stdin_fd = -1;
    int stdout_fd = -1;
    GError *err = NULL;

    gboolean ok = g_spawn_async_with_pipes(
        work_dir,
        argv,
        NULL,
        G_SPAWN_DO_NOT_REAP_CHILD,
        NULL,
        NULL,
        &g_py_pid,
        &stdin_fd,
        &stdout_fd,
        NULL,
        &err
    );

    g_free(work_dir);
    g_free(py);
    g_free(script);

    if (!ok) {
        *err_out = g_strdup(err ? err->message : "Error lanzando python3");
        if (err) g_error_free(err);
        return 0;
    }

    g_py_stdin_fd = stdin_fd;
    g_py_stdout_fp = fdopen(stdout_fd, "r");
    if (!g_py_stdout_fp) {
        close(stdout_fd);
        stop_py_worker();
        *err_out = g_strdup("Error abriendo stdout de worker");
        return 0;
    }
    return 1;
}

static gboolean on_job_progress_idle(gpointer data) {
    JobUiUpdate *u = (JobUiUpdate *)data;
    if (!u->item->disposed && !u->job->cancelled) {
        gtk_widget_show(u->item->progress_bar);
        gtk_widget_show(u->item->progress_label);
        gtk_progress_bar_set_fraction(GTK_PROGRESS_BAR(u->item->progress_bar), CLAMP(u->pct / 100.0, 0.04, 0.96));
        char txt[64];
        if (g_strcmp0(u->stage, "downloading_model") == 0) g_snprintf(txt, sizeof(txt), "Descargando...");
        else if (g_strcmp0(u->stage, "loading_model") == 0 || g_strcmp0(u->stage, "loading_enhancer") == 0) g_snprintf(txt, sizeof(txt), "Cargando IA...");
        else if (g_strcmp0(u->stage, "enhance") == 0) g_snprintf(txt, sizeof(txt), "HD %d%%", u->pct);
        else if (g_strcmp0(u->stage, "watermark") == 0) g_snprintf(txt, sizeof(txt), "Marca %d%%", u->pct);
        else if (g_strcmp0(u->stage, "wm_download") == 0) g_snprintf(txt, sizeof(txt), "Descargando modelo %d%%", u->pct);
        else if (g_strcmp0(u->stage, "mask") == 0) g_snprintf(txt, sizeof(txt), "Detectando...");
        else if (g_strcmp0(u->stage, "compose") == 0) g_snprintf(txt, sizeof(txt), "Refinando...");
        else g_snprintf(txt, sizeof(txt), "%d%%", u->pct);
        gtk_label_set_text(GTK_LABEL(u->item->progress_label), txt);
        if (g_footer_label) {
            char ftxt[96];
            g_snprintf(ftxt, sizeof(ftxt), "Procesando con IA... %d%%", u->pct);
            gtk_label_set_text(GTK_LABEL(g_footer_label), ftxt);
        }
    }
    g_free(u->stage);
    g_free(u);
    return G_SOURCE_REMOVE;
}

static void refresh_card_display(ShelfItem *item) {
    if (!item || item->disposed) return;
    char *bname = g_path_get_basename(item->file_path);
    gtk_label_set_text(GTK_LABEL(item->name_label), bname);
    g_free(bname);

    GError *err = NULL;
    const char *thumb_src = (item->preview_path && g_file_test(item->preview_path, G_FILE_TEST_EXISTS))
        ? item->preview_path : item->file_path;
    GdkPixbuf *pb = gdk_pixbuf_new_from_file_at_scale(thumb_src, 82, 70, TRUE, &err);
    if (pb) {
        gtk_image_set_from_pixbuf(GTK_IMAGE(item->image_widget), pb);
        g_object_unref(pb);
    } else if (err) {
        g_error_free(err);
    }

    char badge[32] = "";
    const char *b = "";
    int svg = g_strcmp0(item->active_format, "svg") == 0;
    if (g_strcmp0(item->active_bg, "transparent") == 0) b = svg ? "SVG" : "PNG";
    else if (g_strcmp0(item->active_bg, "white") == 0) b = svg ? "BLANCO SVG" : "BLANCO";
    else if (svg) b = "SVG";
    if (g_strcmp0(item->active_enhance, "off") != 0) {
        char *up = g_ascii_strup(item->active_enhance, -1);
        if (*b) g_snprintf(badge, sizeof(badge), "%s %s", b, up);
        else g_snprintf(badge, sizeof(badge), "HD %s", up);
        g_free(up);
    } else {
        g_snprintf(badge, sizeof(badge), "%s", b);
    }

    if (*badge) {
        gtk_label_set_text(GTK_LABEL(item->badge_label), badge);
        gtk_widget_show(item->badge_label);
    } else {
        gtk_widget_hide(item->badge_label);
    }
}

static void adopt_regions(ShelfItem *item, GArray *regions) {
    if (regions == item->regions) return;
    g_array_set_size(item->regions, 0);
    g_array_append_vals(item->regions, regions->data, regions->len);
}

static gboolean on_job_complete_idle(gpointer data) {
    JobUiUpdate *u = (JobUiUpdate *)data;
    ShelfItem *item = u->item;
    if (!item->disposed && !u->job->cancelled) {
        if (item->active_job == u->job) {
            item->active_job = NULL;
        }
        gtk_widget_hide(item->progress_bar);
        gtk_widget_hide(item->progress_label);
        if (u->ok && u->output_path && g_file_test(u->output_path, G_FILE_TEST_EXISTS)) {
            BgJob *j = u->job;
            char *key = build_cache_key(j->bg_mode, j->enhance_mode, j->wm_mode, j->out_format, j->regions);
            g_hash_table_insert(item->cached_previews, g_strdup(key), g_strdup(u->preview_path));
            g_hash_table_insert(item->cached_outputs, key, g_strdup(u->output_path));
            g_free(item->file_path);
            item->file_path = g_strdup(u->output_path);
            g_free(item->preview_path);
            item->preview_path = g_strdup(u->preview_path);
            g_free(item->active_bg);
            item->active_bg = g_strdup(j->bg_mode);
            g_free(item->active_enhance);
            item->active_enhance = g_strdup(j->enhance_mode);
            g_free(item->active_wm);
            item->active_wm = g_strdup(j->wm_mode);
            g_free(item->active_format);
            item->active_format = g_strdup(j->out_format);
            adopt_regions(item, j->regions);
            refresh_card_display(item);
            if (g_footer_label) {
                gtk_label_set_text(GTK_LABEL(g_footer_label), (u->engine && strstr(u->engine, "wm:none"))
                    ? "No se detectó texto; usa «Marcar marca de agua…»"
                    : "¡Listo! Arrastra la miniatura a tu editor");
            }
        } else if (g_footer_label) {
            gtk_label_set_text(GTK_LABEL(g_footer_label), u->error_msg ? u->error_msg : "Error procesando; usando Original");
        }
        update_shelf_chrome();
    }

    free_bg_job(u->job);
    g_free(u->output_path);
    g_free(u->preview_path);
    g_free(u->error_msg);
    g_free(u->engine);
    g_free(u);
    return G_SOURCE_REMOVE;
}

static void post_progress(BgJob *job, const char *stage, int pct) {
    if (!g_has_display || job->cancelled || job->item->disposed) return;
    JobUiUpdate *u = g_new0(JobUiUpdate, 1);
    u->item = job->item;
    u->job = job;
    u->stage = g_strdup(stage);
    u->pct = pct;
    g_idle_add(on_job_progress_idle, u);
}

static void post_complete(BgJob *job, int ok, const char *output_path, const char *preview_path, const char *err_msg,
                          const char *engine) {
    if (!g_has_display) {
        free_bg_job(job);
        return;
    }
    JobUiUpdate *u = g_new0(JobUiUpdate, 1);
    u->ok = ok;
    u->output_path = output_path ? g_strdup(output_path) : NULL;
    u->preview_path = (preview_path && *preview_path) ? g_strdup(preview_path) : NULL;
    u->error_msg = err_msg ? g_strdup(err_msg) : NULL;
    u->engine = g_strdup(engine);
    u->item = job->item;
    u->job = job;
    g_idle_add(on_job_complete_idle, u);
}

static void *py_worker_loop(void *arg) {
    (void)arg;
    while (1) {
        pthread_mutex_lock(&g_queue_lock);
        while (!g_job_head && !g_shutting_down) {
            pthread_cond_wait(&g_queue_cond, &g_queue_lock);
        }
        if (g_shutting_down) {
            pthread_mutex_unlock(&g_queue_lock);
            break;
        }
        BgJob *job = g_job_head;
        g_job_head = job->next;
        if (!g_job_head) g_job_tail = NULL;
        pthread_mutex_unlock(&g_queue_lock);

        if (job->cancelled) {
            post_complete(job, 0, NULL, NULL, NULL, NULL);
            continue;
        }

        char *start_err = NULL;
        if (!ensure_py_worker(&start_err)) {
            post_complete(job, 0, NULL, NULL, start_err, NULL);
            g_free(start_err);
            continue;
        }

        JsonBuilder *b = json_builder_new();
        json_builder_begin_object(b);
        json_builder_set_member_name(b, "id");
        json_builder_add_string_value(b, job->id);
        json_builder_set_member_name(b, "input");
        json_builder_add_string_value(b, job->input_path);
        json_builder_set_member_name(b, "output");
        json_builder_add_string_value(b, job->output_path);
        json_builder_set_member_name(b, "mode");
        json_builder_add_string_value(b, job->bg_mode);
        json_builder_set_member_name(b, "enhance");
        json_builder_add_string_value(b, job->enhance_mode);
        json_builder_set_member_name(b, "watermark");
        json_builder_add_string_value(b, job->wm_mode);
        json_builder_set_member_name(b, "regions");
        json_builder_begin_array(b);
        for (guint i = 0; job->regions && i < job->regions->len; i++) {
            WmRegion *r = &g_array_index(job->regions, WmRegion, i);
            json_builder_begin_array(b);
            for (int k = 0; k < 4; k++) json_builder_add_int_value(b, (*r)[k]);
            json_builder_end_array(b);
        }
        json_builder_end_array(b);
        json_builder_set_member_name(b, "format");
        json_builder_add_string_value(b, job->out_format);
        json_builder_end_object(b);

        JsonGenerator *gen = json_generator_new();
        JsonNode *root = json_builder_get_root(b);
        json_generator_set_root(gen, root);
        gsize len = 0;
        gchar *line = json_generator_to_data(gen, &len);
        (void)write_exact(g_py_stdin_fd, line, len);
        (void)write_exact(g_py_stdin_fd, "\n", 1);
        g_free(line);
        json_node_unref(root);
        g_object_unref(gen);
        g_object_unref(b);

        char buf[65536];
        int finished = 0;
        while (fgets(buf, sizeof(buf), g_py_stdout_fp) != NULL) {
            g_strstrip(buf);
            if (!*buf) continue;
            JsonParser *parser = json_parser_new();
            if (!json_parser_load_from_data(parser, buf, -1, NULL)) {
                g_object_unref(parser);
                continue;
            }
            JsonNode *r = json_parser_get_root(parser);
            if (r && JSON_NODE_HOLDS_OBJECT(r)) {
                JsonObject *obj = json_node_get_object(r);
                const char *ev = json_object_has_member(obj, "event") ? json_object_get_string_member(obj, "event") : "";
                if (g_strcmp0(ev, "loading_model") == 0) {
                    post_progress(job, "loading_model", 12);
                } else if (g_strcmp0(ev, "progress") == 0) {
                    const char *eid = json_object_has_member(obj, "id") ? json_object_get_string_member(obj, "id") : "";
                    if (g_strcmp0(eid, job->id) == 0) {
                        const char *st = json_object_has_member(obj, "stage") ? json_object_get_string_member(obj, "stage") : "";
                        int pct = json_object_has_member(obj, "pct") ? (int)json_object_get_int_member(obj, "pct") : 50;
                        post_progress(job, st, pct);
                    }
                } else if (g_strcmp0(ev, "done") == 0) {
                    const char *eid = json_object_has_member(obj, "id") ? json_object_get_string_member(obj, "id") : "";
                    if (g_strcmp0(eid, job->id) == 0) {
                        int ok = json_object_has_member(obj, "ok") ? json_object_get_boolean_member(obj, "ok") : 0;
                        const char *outp = (ok && json_object_has_member(obj, "output")) ? json_object_get_string_member(obj, "output") : NULL;
                        const char *prev = (ok && json_object_has_member(obj, "preview")) ? json_object_get_string_member(obj, "preview") : NULL;
                        const char *em = (!ok && json_object_has_member(obj, "error")) ? json_object_get_string_member(obj, "error") : NULL;
                        const char *eng = (ok && json_object_has_member(obj, "engine")) ? json_object_get_string_member(obj, "engine") : NULL;
                        post_complete(job, ok, outp, prev, em, eng);
                        finished = 1;
                        g_object_unref(parser);
                        break;
                    }
                }
            }
            g_object_unref(parser);
        }

        if (!finished) {
            stop_py_worker();
            post_complete(job, 0, NULL, NULL, "El proceso de IA se cerro inesperadamente", NULL);
        }
    }
    stop_py_worker();
    return NULL;
}

static void enqueue_bg_job(BgJob *job) {
    pthread_mutex_lock(&g_queue_lock);
    if (g_shutting_down) {
        pthread_mutex_unlock(&g_queue_lock);
        return;
    }
    job->next = NULL;
    if (g_job_tail) g_job_tail->next = job;
    else g_job_head = job;
    g_job_tail = job;
    if (!g_worker_thread_started) {
        g_worker_thread_started = 1;
        pthread_create(&g_worker_thread, NULL, py_worker_loop, NULL);
    }
    pthread_cond_signal(&g_queue_cond);
    pthread_mutex_unlock(&g_queue_lock);
}

static void sync_mode_buttons_ui(void) {
    if (!g_has_display || !g_window) return;
    g_updating_mode_ui = 1;
    const char *bgs[3] = {"original", "white", "transparent"};
    for (int i = 0; i < 3; i++) {
        if (g_bg_btns[i]) {
            gtk_toggle_button_set_active(GTK_TOGGLE_BUTTON(g_bg_btns[i]), g_strcmp0(g_current_bg_mode, bgs[i]) == 0);
        }
    }
    const char *enhs[4] = {"off", "1x", "2x", "4x"};
    for (int i = 0; i < 4; i++) {
        if (g_enh_btns[i]) {
            gtk_toggle_button_set_active(GTK_TOGGLE_BUTTON(g_enh_btns[i]), g_strcmp0(g_current_enhance_mode, enhs[i]) == 0);
        }
    }
    const char *wms[2] = {"off", "auto"};
    const char *fmts[2] = {"png", "svg"};
    for (int i = 0; i < 2; i++) {
        if (g_wm_btns[i]) {
            gtk_toggle_button_set_active(GTK_TOGGLE_BUTTON(g_wm_btns[i]), g_strcmp0(g_current_wm_mode, wms[i]) == 0);
        }
        if (g_fmt_btns[i]) {
            gtk_toggle_button_set_active(GTK_TOGGLE_BUTTON(g_fmt_btns[i]), g_strcmp0(g_current_out_format, fmts[i]) == 0);
        }
    }
    g_updating_mode_ui = 0;
}

static void update_shelf_chrome(void) {
    if (!g_has_display || !g_window) return;
    guint n = g_items ? g_items->len : 0;
    char cnt_buf[16];
    g_snprintf(cnt_buf, sizeof(cnt_buf), "%u", n);
    if (g_count_label) gtk_label_set_text(GTK_LABEL(g_count_label), cnt_buf);
    if (g_empty_label) gtk_widget_set_visible(g_empty_label, n == 0);
    if (g_drag_all_btn) gtk_widget_set_sensitive(g_drag_all_btn, n > 0);
    if (g_clear_btn) gtk_widget_set_sensitive(g_clear_btn, n > 0);
}

static void on_card_drag_data_get(GtkWidget *w, GdkDragContext *ctx, GtkSelectionData *sel, guint info, guint time_val, gpointer data) {
    (void)w; (void)ctx; (void)info; (void)time_val;
    ShelfItem *item = (ShelfItem *)data;
    if (!item || item->disposed || !item->file_path || !g_file_test(item->file_path, G_FILE_TEST_EXISTS)) return;
    gchar *uri = g_filename_to_uri(item->file_path, NULL, NULL);
    if (uri) {
        gchar *uris[2] = {uri, NULL};
        gtk_selection_data_set_uris(sel, uris);
        g_free(uri);
    }
}

static void on_drag_all_data_get(GtkWidget *w, GdkDragContext *ctx, GtkSelectionData *sel, guint info, guint time_val, gpointer data) {
    (void)w; (void)ctx; (void)info; (void)time_val; (void)data;
    if (!g_items || g_items->len == 0) return;
    GPtrArray *uris = g_ptr_array_new_with_free_func(g_free);
    for (guint i = 0; i < g_items->len; i++) {
        ShelfItem *it = (ShelfItem *)g_ptr_array_index(g_items, i);
        if (!it->disposed && !it->active_job && it->file_path && g_file_test(it->file_path, G_FILE_TEST_EXISTS)) {
            gchar *u = g_filename_to_uri(it->file_path, NULL, NULL);
            if (u) g_ptr_array_add(uris, u);
        }
    }
    if (uris->len > 0) {
        g_ptr_array_add(uris, NULL);
        gtk_selection_data_set_uris(sel, (gchar **)uris->pdata);
    }
    g_ptr_array_free(uris, TRUE);
}

static void on_menu_bg_selected(GtkMenuItem *mi, gpointer data) {
    (void)mi;
    ShelfItem *item = (ShelfItem *)g_object_get_data(G_OBJECT(mi), "item");
    const char *mode = (const char *)data;
    if (item && !item->disposed) start_processing(item, mode, item->active_enhance, item->active_wm, item->active_format, NULL);
}

static void on_menu_enh_selected(GtkMenuItem *mi, gpointer data) {
    (void)mi;
    ShelfItem *item = (ShelfItem *)g_object_get_data(G_OBJECT(mi), "item");
    const char *enh = (const char *)data;
    if (item && !item->disposed) start_processing(item, item->active_bg, enh, item->active_wm, item->active_format, NULL);
}

static void on_menu_wm_selected(GtkMenuItem *mi, gpointer data) {
    ShelfItem *item = (ShelfItem *)g_object_get_data(G_OBJECT(mi), "item");
    const char *wm = (const char *)data;
    if (item && !item->disposed) start_processing(item, item->active_bg, item->active_enhance, wm, item->active_format, NULL);
}

static void on_menu_fmt_selected(GtkMenuItem *mi, gpointer data) {
    ShelfItem *item = (ShelfItem *)g_object_get_data(G_OBJECT(mi), "item");
    const char *fmt = (const char *)data;
    if (item && !item->disposed) start_processing(item, item->active_bg, item->active_enhance, item->active_wm, fmt, NULL);
}

// --- Watermark region editor ---

// r and view_img in view pixels (Y down, top-left origin). Writes [x,y,w,h] in EXIF-oriented original
// pixels, clipped to the image; returns FALSE (out = zeros) if nothing is left.
static gboolean view_rect_to_image_rect(const GdkRectangle *r, const GdkRectangle *view_img,
                                        int orig_w, int orig_h, int out[4]) {
    out[0] = out[1] = out[2] = out[3] = 0;
    int x0 = MAX(r->x, view_img->x);
    int y0 = MAX(r->y, view_img->y);
    int x1 = MIN(r->x + r->width, view_img->x + view_img->width);
    int y1 = MIN(r->y + r->height, view_img->y + view_img->height);
    if (x1 <= x0 || y1 <= y0 || view_img->width <= 0 || view_img->height <= 0) return FALSE;
    double sx = (double)orig_w / view_img->width;
    double sy = (double)orig_h / view_img->height;
    // Values are >= 0, so +0.5 truncation rounds half away from zero (no libm needed)
    int ix0 = (int)((x0 - view_img->x) * sx + 0.5);
    int iy0 = (int)((y0 - view_img->y) * sy + 0.5);
    int ix1 = (int)((x1 - view_img->x) * sx + 0.5);
    int iy1 = (int)((y1 - view_img->y) * sy + 0.5);
    if (ix1 <= ix0 || iy1 <= iy0) return FALSE;
    out[0] = ix0;
    out[1] = iy0;
    out[2] = ix1 - ix0;
    out[3] = iy1 - iy0;
    return TRUE;
}

typedef struct {
    GtkWidget *area;
    GdkPixbuf *pixbuf;   /* shown image, owned */
    int orig_w, orig_h;  /* EXIF-oriented original size */
    GArray *existing;    /* WmRegion copy, read-only */
    GArray *new_rects;   /* GdkRectangle in view pixels */
    int dragging;
    int start_x, start_y;
    GdkRectangle drag;
} WmEditor;

// Aspect-fit, centered
static GdkRectangle wm_editor_image_rect(WmEditor *ed) {
    GdkRectangle ir = {0, 0, 0, 0};
    int cw = gtk_widget_get_allocated_width(ed->area);
    int ch = gtk_widget_get_allocated_height(ed->area);
    int pw = gdk_pixbuf_get_width(ed->pixbuf);
    int ph = gdk_pixbuf_get_height(ed->pixbuf);
    if (cw <= 0 || ch <= 0 || pw <= 0 || ph <= 0) return ir;
    double k = MIN((double)cw / pw, (double)ch / ph);
    ir.width = (int)(pw * k);
    ir.height = (int)(ph * k);
    ir.x = (cw - ir.width) / 2;
    ir.y = (ch - ir.height) / 2;
    return ir;
}

static gboolean on_wm_editor_draw(GtkWidget *w, cairo_t *cr, gpointer data) {
    WmEditor *ed = (WmEditor *)data;
    cairo_set_source_rgb(cr, 14 / 255.0, 17 / 255.0, 26 / 255.0);
    cairo_paint(cr);
    GdkRectangle ir = wm_editor_image_rect(ed);
    if (ir.width <= 0 || ir.height <= 0 || ed->orig_w <= 0 || ed->orig_h <= 0) return FALSE;

    cairo_save(cr);
    cairo_translate(cr, ir.x, ir.y);
    cairo_scale(cr, (double)ir.width / gdk_pixbuf_get_width(ed->pixbuf),
                (double)ir.height / gdk_pixbuf_get_height(ed->pixbuf));
    gdk_cairo_set_source_pixbuf(cr, ed->pixbuf, 0, 0);
    cairo_paint(cr);
    cairo_restore(cr);

    // Existing regions are read-only: fainter fill, no outline
    double kx = (double)ir.width / ed->orig_w;
    double ky = (double)ir.height / ed->orig_h;
    cairo_set_source_rgba(cr, 1.0, 59 / 255.0, 48 / 255.0, 55 / 255.0);
    for (guint i = 0; i < ed->existing->len; i++) {
        WmRegion *r = &g_array_index(ed->existing, WmRegion, i);
        cairo_rectangle(cr, ir.x + (*r)[0] * kx, ir.y + (*r)[1] * ky, (*r)[2] * kx, (*r)[3] * ky);
    }
    cairo_fill(cr);

    cairo_set_line_width(cr, 1.0);
    guint n = ed->new_rects->len;
    for (guint i = 0; i <= n; i++) {
        GdkRectangle *r;
        if (i < n) r = &g_array_index(ed->new_rects, GdkRectangle, i);
        else if (ed->dragging && ed->drag.width > 0 && ed->drag.height > 0) r = &ed->drag;
        else break;
        cairo_rectangle(cr, r->x, r->y, r->width, r->height);
        cairo_set_source_rgba(cr, 1.0, 59 / 255.0, 48 / 255.0, 90 / 255.0);
        cairo_fill(cr);
        cairo_rectangle(cr, r->x + 0.5, r->y + 0.5, r->width - 1, r->height - 1);
        cairo_set_source_rgba(cr, 1.0, 59 / 255.0, 48 / 255.0, 230 / 255.0);
        cairo_stroke(cr);
    }
    (void)w;
    return FALSE;
}

static gboolean on_wm_editor_press(GtkWidget *w, GdkEventButton *ev, gpointer data) {
    (void)w;
    WmEditor *ed = (WmEditor *)data;
    if (ev->type != GDK_BUTTON_PRESS || ev->button != 1) return FALSE;
    ed->dragging = 1;
    ed->start_x = (int)ev->x;
    ed->start_y = (int)ev->y;
    ed->drag = (GdkRectangle){0, 0, 0, 0};
    return TRUE;
}

static gboolean on_wm_editor_motion(GtkWidget *w, GdkEventMotion *ev, gpointer data) {
    WmEditor *ed = (WmEditor *)data;
    if (!ed->dragging) return FALSE;
    int x = (int)ev->x;
    int y = (int)ev->y;
    GdkRectangle r = {MIN(ed->start_x, x), MIN(ed->start_y, y), ABS(x - ed->start_x), ABS(y - ed->start_y)};
    GdkRectangle ir = wm_editor_image_rect(ed);
    if (!gdk_rectangle_intersect(&r, &ir, &ed->drag)) ed->drag = (GdkRectangle){0, 0, 0, 0};
    gtk_widget_queue_draw(w);
    return TRUE;
}

static gboolean on_wm_editor_release(GtkWidget *w, GdkEventButton *ev, gpointer data) {
    WmEditor *ed = (WmEditor *)data;
    if (ev->button != 1 || !ed->dragging) return FALSE;
    if (ed->drag.width >= 4 && ed->drag.height >= 4) {
        g_array_append_val(ed->new_rects, ed->drag);
    } else {
        // Plain click removes a new rectangle; existing regions stay (regions only accumulate)
        for (guint i = ed->new_rects->len; i > 0; i--) {
            GdkRectangle *r = &g_array_index(ed->new_rects, GdkRectangle, i - 1);
            if (ed->start_x >= r->x && ed->start_x < r->x + r->width &&
                ed->start_y >= r->y && ed->start_y < r->y + r->height) {
                g_array_remove_index(ed->new_rects, i - 1);
                break;
            }
        }
    }
    ed->dragging = 0;
    ed->drag = (GdkRectangle){0, 0, 0, 0};
    gtk_widget_queue_draw(w);
    return TRUE;
}

static void on_wm_editor_realize(GtkWidget *w, gpointer data) {
    (void)data;
    GdkCursor *c = gdk_cursor_new_for_display(gtk_widget_get_display(w), GDK_CROSSHAIR);
    gdk_window_set_cursor(gtk_widget_get_window(w), c);
    if (c) g_object_unref(c);
}

static gboolean path_is_svg(const char *p) {
    const char *dot = p ? strrchr(p, '.') : NULL;
    return dot && g_ascii_strcasecmp(dot, ".svg") == 0;
}

// Loads path rotated per EXIF (matches the worker's exif_transpose); NULL on failure. Never SVG.
static GdkPixbuf *load_oriented_pixbuf(const char *path) {
    if (!path || path_is_svg(path)) return NULL;
    GdkPixbuf *raw = gdk_pixbuf_new_from_file(path, NULL);
    if (!raw) return NULL;
    GdkPixbuf *o = gdk_pixbuf_apply_embedded_orientation(raw);
    g_object_unref(raw);
    return o;
}

static void open_watermark_editor(ShelfItem *item) {
    if (!item || item->disposed || !g_window) return;
    GdkPixbuf *orig = load_oriented_pixbuf(item->original_path);
    const char *shown = (item->preview_path && g_file_test(item->preview_path, G_FILE_TEST_EXISTS))
        ? item->preview_path : item->file_path;
    GdkPixbuf *pb = NULL;
    if (orig && !path_is_svg(shown)) {
        pb = g_strcmp0(shown, item->original_path) == 0 ? g_object_ref(orig) : gdk_pixbuf_new_from_file(shown, NULL);
    }
    if (!pb) {
        if (orig) g_object_unref(orig);
        if (g_footer_label) gtk_label_set_text(GTK_LABEL(g_footer_label), "No se pudo abrir la imagen para marcar");
        return;
    }

    WmEditor ed = {0};
    ed.pixbuf = pb;
    ed.orig_w = gdk_pixbuf_get_width(orig);
    ed.orig_h = gdk_pixbuf_get_height(orig);
    g_object_unref(orig);
    ed.existing = g_array_sized_new(FALSE, FALSE, sizeof(WmRegion), item->regions->len);
    g_array_append_vals(ed.existing, item->regions->data, item->regions->len);
    ed.new_rects = g_array_new(FALSE, FALSE, sizeof(GdkRectangle));
    // The host can remove the item while the dialog's nested loop runs; recheck by identity + path
    char *orig_path = g_strdup(item->original_path);

    GtkWidget *dlg = gtk_dialog_new_with_buttons("Marcar marca de agua", GTK_WINDOW(g_window),
        GTK_DIALOG_MODAL | GTK_DIALOG_DESTROY_WITH_PARENT,
        "Cancelar", GTK_RESPONSE_CANCEL, "Borrar marcas", GTK_RESPONSE_ACCEPT, NULL);
    gtk_dialog_set_default_response(GTK_DIALOG(dlg), GTK_RESPONSE_ACCEPT);
    gtk_window_set_keep_above(GTK_WINDOW(dlg), TRUE);
    gtk_window_set_resizable(GTK_WINDOW(dlg), FALSE);
    GdkVisual *visual = gdk_screen_get_rgba_visual(gtk_widget_get_screen(dlg));
    if (visual) gtk_widget_set_visual(dlg, visual);
    // Same glass pills as the shelf (the screen-wide CSS also styles the dialog's window node)
    gtk_style_context_add_class(gtk_widget_get_style_context(
        gtk_dialog_get_widget_for_response(GTK_DIALOG(dlg), GTK_RESPONSE_CANCEL)), "mode-pill");
    gtk_style_context_add_class(gtk_widget_get_style_context(
        gtk_dialog_get_widget_for_response(GTK_DIALOG(dlg), GTK_RESPONSE_ACCEPT)), "accent-pill");

    GtkWidget *content = gtk_dialog_get_content_area(GTK_DIALOG(dlg));
    gtk_container_set_border_width(GTK_CONTAINER(content), 12);
    gtk_box_set_spacing(GTK_BOX(content), 8);
    ed.area = gtk_drawing_area_new();
    gtk_widget_set_size_request(ed.area, 576, 432);
    gtk_widget_add_events(ed.area, GDK_BUTTON_PRESS_MASK | GDK_BUTTON_RELEASE_MASK | GDK_POINTER_MOTION_MASK);
    g_signal_connect(ed.area, "draw", G_CALLBACK(on_wm_editor_draw), &ed);
    g_signal_connect(ed.area, "button-press-event", G_CALLBACK(on_wm_editor_press), &ed);
    g_signal_connect(ed.area, "motion-notify-event", G_CALLBACK(on_wm_editor_motion), &ed);
    g_signal_connect(ed.area, "button-release-event", G_CALLBACK(on_wm_editor_release), &ed);
    g_signal_connect(ed.area, "realize", G_CALLBACK(on_wm_editor_realize), NULL);
    gtk_box_pack_start(GTK_BOX(content), ed.area, TRUE, TRUE, 0);
    GtkWidget *hint = gtk_label_new("Arrastra para marcar · clic en una marca nueva para quitarla");
    gtk_style_context_add_class(gtk_widget_get_style_context(hint), "wm-hint");
    gtk_widget_set_halign(hint, GTK_ALIGN_START);
    gtk_box_pack_start(GTK_BOX(content), hint, FALSE, FALSE, 0);
    gtk_widget_show_all(dlg);

    int response = gtk_dialog_run(GTK_DIALOG(dlg));
    GArray *added = g_array_new(FALSE, FALSE, sizeof(WmRegion));
    if (response == GTK_RESPONSE_ACCEPT) {
        GdkRectangle ir = wm_editor_image_rect(&ed);
        for (guint i = 0; i < ed.new_rects->len; i++) {
            WmRegion r;
            if (view_rect_to_image_rect(&g_array_index(ed.new_rects, GdkRectangle, i), &ir, ed.orig_w, ed.orig_h, r)) {
                g_array_append_val(added, r);
            }
        }
    }
    gtk_widget_destroy(dlg);

    gboolean alive = FALSE;
    for (guint i = 0; g_items && i < g_items->len; i++) {
        ShelfItem *it = (ShelfItem *)g_ptr_array_index(g_items, i);
        if (it == item && !it->disposed && g_strcmp0(it->original_path, orig_path) == 0) alive = TRUE;
    }
    if (alive && added->len > 0) {
        GArray *regions = g_array_sized_new(FALSE, FALSE, sizeof(WmRegion), item->regions->len + added->len);
        g_array_append_vals(regions, item->regions->data, item->regions->len);
        g_array_append_vals(regions, added->data, added->len);
        start_processing(item, item->active_bg, item->active_enhance, item->active_wm, item->active_format, regions);
        g_array_unref(regions);
    }

    g_array_unref(added);
    g_array_unref(ed.new_rects);
    g_array_unref(ed.existing);
    g_object_unref(ed.pixbuf);
    g_free(orig_path);
}

static void on_menu_mark_selected(GtkMenuItem *mi, gpointer data) {
    (void)mi;
    open_watermark_editor((ShelfItem *)data);
}

static void on_menu_remove_selected(GtkMenuItem *mi, gpointer data) {
    (void)mi;
    remove_shelf_item((ShelfItem *)data);
}

static gboolean on_card_button_press(GtkWidget *w, GdkEventButton *ev, gpointer data) {
    (void)w;
    ShelfItem *item = (ShelfItem *)data;
    if (ev->type == GDK_BUTTON_PRESS && ev->button == 3 && item && !item->disposed) {
        GtkWidget *menu = gtk_menu_new();
        const char *bg_labels[3] = {"Original", "Fondo blanco", "Sin fondo (Transparente)"};
        const char *bg_vals[3] = {"original", "white", "transparent"};
        for (int i = 0; i < 3; i++) {
            GtkWidget *mi = gtk_menu_item_new_with_label(bg_labels[i]);
            g_object_set_data(G_OBJECT(mi), "item", item);
            g_signal_connect(mi, "activate", G_CALLBACK(on_menu_bg_selected), (gpointer)bg_vals[i]);
            gtk_menu_shell_append(GTK_MENU_SHELL(menu), mi);
        }
        gtk_menu_shell_append(GTK_MENU_SHELL(menu), gtk_separator_menu_item_new());
        const char *enh_labels[4] = {"Mejorar: Off", "Mejorar: 1x", "Mejorar: 2x", "Mejorar: 4x"};
        const char *enh_vals[4] = {"off", "1x", "2x", "4x"};
        for (int i = 0; i < 4; i++) {
            GtkWidget *mi = gtk_menu_item_new_with_label(enh_labels[i]);
            g_object_set_data(G_OBJECT(mi), "item", item);
            g_signal_connect(mi, "activate", G_CALLBACK(on_menu_enh_selected), (gpointer)enh_vals[i]);
            gtk_menu_shell_append(GTK_MENU_SHELL(menu), mi);
        }
        gtk_menu_shell_append(GTK_MENU_SHELL(menu), gtk_separator_menu_item_new());
        const char *wm_labels[2] = {"Marca de agua: Off", "Marca de agua: Auto"};
        const char *wm_vals[2] = {"off", "auto"};
        for (int i = 0; i < 2; i++) {
            GtkWidget *mi = gtk_menu_item_new_with_label(wm_labels[i]);
            g_object_set_data(G_OBJECT(mi), "item", item);
            g_signal_connect(mi, "activate", G_CALLBACK(on_menu_wm_selected), (gpointer)wm_vals[i]);
            gtk_menu_shell_append(GTK_MENU_SHELL(menu), mi);
        }
        GtkWidget *mark = gtk_menu_item_new_with_label("Marcar marca de agua…");
        g_signal_connect(mark, "activate", G_CALLBACK(on_menu_mark_selected), item);
        gtk_menu_shell_append(GTK_MENU_SHELL(menu), mark);
        gtk_menu_shell_append(GTK_MENU_SHELL(menu), gtk_separator_menu_item_new());
        const char *fmt_labels[2] = {"Formato: PNG", "Formato: SVG"};
        const char *fmt_vals[2] = {"png", "svg"};
        for (int i = 0; i < 2; i++) {
            GtkWidget *mi = gtk_menu_item_new_with_label(fmt_labels[i]);
            g_object_set_data(G_OBJECT(mi), "item", item);
            g_signal_connect(mi, "activate", G_CALLBACK(on_menu_fmt_selected), (gpointer)fmt_vals[i]);
            gtk_menu_shell_append(GTK_MENU_SHELL(menu), mi);
        }
        gtk_menu_shell_append(GTK_MENU_SHELL(menu), gtk_separator_menu_item_new());
        GtkWidget *rm = gtk_menu_item_new_with_label("Quitar del estante");
        g_signal_connect(rm, "activate", G_CALLBACK(on_menu_remove_selected), item);
        gtk_menu_shell_append(GTK_MENU_SHELL(menu), rm);
        gtk_widget_show_all(menu);
        gtk_menu_popup_at_pointer(GTK_MENU(menu), (GdkEvent *)ev);
        return TRUE;
    }
    return FALSE;
}

static void on_card_remove_clicked(GtkButton *btn, gpointer data) {
    (void)btn;
    remove_shelf_item((ShelfItem *)data);
}

static void free_shelf_item_struct(ShelfItem *item) {
    if (!item) return;
    g_free(item->original_path);
    g_free(item->file_path);
    g_free(item->active_bg);
    g_free(item->active_enhance);
    g_free(item->active_wm);
    g_free(item->active_format);
    g_free(item->preview_path);
    if (item->regions) g_array_unref(item->regions);
    if (item->cached_outputs) g_hash_table_destroy(item->cached_outputs);
    if (item->cached_previews) g_hash_table_destroy(item->cached_previews);
    g_free(item);
}

static void remove_shelf_item(ShelfItem *item) {
    if (!item || item->disposed) return;
    item->disposed = 1;
    if (item->active_job) {
        item->active_job->cancelled = 1;
        item->active_job = NULL;
    }
    if (item->card_box && gtk_widget_get_parent(item->card_box)) {
        GtkWidget *parent = gtk_widget_get_parent(item->card_box);
        if (GTK_IS_FLOW_BOX_CHILD(parent)) {
            gtk_widget_destroy(parent);
        } else {
            gtk_widget_destroy(item->card_box);
        }
    }
    if (g_items) g_ptr_array_remove(g_items, item);
    free_shelf_item_struct(item);
    update_shelf_chrome();
}

static void clear_shelf_items(void) {
    if (!g_items) return;
    while (g_items->len > 0) {
        ShelfItem *it = (ShelfItem *)g_ptr_array_index(g_items, 0);
        remove_shelf_item(it);
    }
    update_shelf_chrome();
}

static void set_item_active(ShelfItem *item, const char *path, const char *preview,
                            const char *bg, const char *enh, const char *wm, const char *fmt) {
    // Dup first: path/preview may point into the item's own cache tables
    char *np = g_strdup(path);
    char *npv = g_strdup(preview);
    g_free(item->file_path);
    item->file_path = np;
    g_free(item->preview_path);
    item->preview_path = npv;
    g_free(item->active_bg);
    item->active_bg = g_strdup(bg);
    g_free(item->active_enhance);
    item->active_enhance = g_strdup(enh);
    g_free(item->active_wm);
    item->active_wm = g_strdup(wm);
    g_free(item->active_format);
    item->active_format = g_strdup(fmt);
    gtk_widget_hide(item->progress_bar);
    gtk_widget_hide(item->progress_label);
    refresh_card_display(item);
}

// regions: the set to render (NULL = item->regions); the item adopts it only once that output exists
static void start_processing(ShelfItem *item, const char *target_bg, const char *target_enh,
                             const char *target_wm, const char *target_fmt, GArray *regions) {
    if (!item || item->disposed) return;
    /* Keep regions from an editor job still running, so changing another option doesn't drop them.
       The cancelled job is freed later on this (main) thread, so its array outlives this call. */
    if (!regions) regions = (item->active_job && item->active_job->regions) ? item->active_job->regions : item->regions;
    const char *bg = normalize_bg_mode(target_bg);
    const char *enh = normalize_enhance_mode(target_enh);
    const char *wm = normalize_watermark_mode(target_wm);
    const char *fmt = normalize_output_format(target_fmt);
    guint n_regions = regions ? regions->len : 0;

    if (item->active_job) {
        item->active_job->cancelled = 1;
        item->active_job = NULL;
    }

    if (g_strcmp0(bg, "original") == 0 && g_strcmp0(enh, "off") == 0 &&
        g_strcmp0(wm, "off") == 0 && g_strcmp0(fmt, "png") == 0 && n_regions == 0) {
        set_item_active(item, item->original_path, NULL, "original", "off", "off", "png");
        return;
    }

    char *cache_key = build_cache_key(bg, enh, wm, fmt, regions);
    const char *cached = (const char *)g_hash_table_lookup(item->cached_outputs, cache_key);
    if (cached && g_file_test(cached, G_FILE_TEST_EXISTS)) {
        const char *cached_prev = (const char *)g_hash_table_lookup(item->cached_previews, cache_key);
        adopt_regions(item, regions);
        set_item_active(item, cached, cached_prev, bg, enh, wm, fmt);
        g_free(cache_key);
        return;
    }
    g_free(cache_key);

    if (!is_bg_available()) {
        if (g_footer_label) gtk_label_set_text(GTK_LABEL(g_footer_label), "python3/rembg no detectado; usando Original");
        return;
    }

    char sub_name[32];
    g_snprintf(sub_name, sizeof(sub_name), "bg_%08x", g_random_int());
    char *out_dir = g_build_filename(g_get_tmp_dir(), "DragImage", sub_name, NULL);
    g_mkdir_with_parents(out_dir, 0755);

    char *base = g_path_get_basename(item->original_path);
    char *dot = strrchr(base, '.');
    if (dot) *dot = '\0';
    GString *out_name = g_string_new(base);
    if (g_strcmp0(wm, "off") != 0 || n_regions > 0) g_string_append(out_name, "_limpia");
    if (g_strcmp0(bg, "white") == 0) g_string_append(out_name, "_blanco");
    else if (g_strcmp0(bg, "transparent") == 0) g_string_append(out_name, "_transparente");
    if (g_strcmp0(enh, "off") != 0) g_string_append_printf(out_name, "_%s", enh);
    g_string_append(out_name, g_strcmp0(fmt, "svg") == 0 ? "_vector.svg" : ".png");

    char *out_path = g_build_filename(out_dir, out_name->str, NULL);
    g_string_free(out_name, TRUE);
    g_free(base);
    g_free(out_dir);

    BgJob *job = g_new0(BgJob, 1);
    job->id = g_strdup_printf("%08x%08x", g_random_int(), g_random_int());
    job->input_path = g_strdup(item->original_path);
    job->output_path = out_path;
    job->bg_mode = g_strdup(bg);
    job->enhance_mode = g_strdup(enh);
    job->wm_mode = g_strdup(wm);
    job->out_format = g_strdup(fmt);
    job->regions = g_array_sized_new(FALSE, FALSE, sizeof(WmRegion), n_regions);
    if (n_regions > 0) g_array_append_vals(job->regions, regions->data, n_regions);
    job->item = item;

    item->active_job = job;
    gtk_progress_bar_set_fraction(GTK_PROGRESS_BAR(item->progress_bar), 0.05);
    gtk_label_set_text(GTK_LABEL(item->progress_label), "En cola...");
    gtk_widget_show(item->progress_bar);
    gtk_widget_show(item->progress_label);

    enqueue_bg_job(job);
}

static void add_file_to_shelf(const char *path, const char *req_bg, const char *req_enh,
                              const char *req_wm, const char *req_fmt) {
    if (!g_has_display || !g_window || !path || !g_file_test(path, G_FILE_TEST_EXISTS)) return;

    for (guint i = 0; i < g_items->len; i++) {
        ShelfItem *it = (ShelfItem *)g_ptr_array_index(g_items, i);
        if (g_strcmp0(it->original_path, path) == 0 || g_strcmp0(it->file_path, path) == 0) {
            return;
        }
    }

    ShelfItem *item = g_new0(ShelfItem, 1);
    item->original_path = g_strdup(path);
    item->file_path = g_strdup(path);
    item->active_bg = g_strdup("original");
    item->active_enhance = g_strdup("off");
    item->active_wm = g_strdup("off");
    item->active_format = g_strdup("png");
    item->regions = g_array_new(FALSE, FALSE, sizeof(WmRegion));
    item->cached_outputs = g_hash_table_new_full(g_str_hash, g_str_equal, g_free, g_free);
    item->cached_previews = g_hash_table_new_full(g_str_hash, g_str_equal, g_free, g_free);

    GtkWidget *event_box = gtk_event_box_new();
    gtk_widget_set_size_request(event_box, 100, 118);
    gtk_style_context_add_class(gtk_widget_get_style_context(event_box), "glass-card");

    GtkWidget *vbox = gtk_box_new(GTK_ORIENTATION_VERTICAL, 3);
    gtk_container_set_border_width(GTK_CONTAINER(vbox), 6);
    gtk_container_add(GTK_CONTAINER(event_box), vbox);

    GtkWidget *overlay = gtk_overlay_new();
    gtk_widget_set_size_request(overlay, 86, 74);
    gtk_box_pack_start(GTK_BOX(vbox), overlay, FALSE, FALSE, 0);

    GtkWidget *img = gtk_image_new();
    gtk_container_add(GTK_CONTAINER(overlay), img);

    GtkWidget *rm_btn = gtk_button_new_with_label("×");
    gtk_style_context_add_class(gtk_widget_get_style_context(rm_btn), "remove-btn");
    gtk_widget_set_halign(rm_btn, GTK_ALIGN_END);
    gtk_widget_set_valign(rm_btn, GTK_ALIGN_START);
    g_signal_connect(rm_btn, "clicked", G_CALLBACK(on_card_remove_clicked), item);
    gtk_overlay_add_overlay(GTK_OVERLAY(overlay), rm_btn);

    GtkWidget *badge = gtk_label_new("");
    gtk_style_context_add_class(gtk_widget_get_style_context(badge), "mode-badge");
    gtk_widget_set_halign(badge, GTK_ALIGN_START);
    gtk_widget_set_valign(badge, GTK_ALIGN_START);
    gtk_overlay_add_overlay(GTK_OVERLAY(overlay), badge);

    GtkWidget *p_lbl = gtk_label_new("");
    gtk_style_context_add_class(gtk_widget_get_style_context(p_lbl), "progress-label");
    gtk_widget_set_halign(p_lbl, GTK_ALIGN_CENTER);
    gtk_widget_set_valign(p_lbl, GTK_ALIGN_CENTER);
    gtk_overlay_add_overlay(GTK_OVERLAY(overlay), p_lbl);

    GtkWidget *p_bar = gtk_progress_bar_new();
    gtk_widget_set_halign(p_bar, GTK_ALIGN_FILL);
    gtk_widget_set_valign(p_bar, GTK_ALIGN_END);
    gtk_overlay_add_overlay(GTK_OVERLAY(overlay), p_bar);

    GtkWidget *name_lbl = gtk_label_new("");
    gtk_label_set_ellipsize(GTK_LABEL(name_lbl), PANGO_ELLIPSIZE_MIDDLE);
    gtk_label_set_max_width_chars(GTK_LABEL(name_lbl), 13);
    gtk_box_pack_start(GTK_BOX(vbox), name_lbl, FALSE, FALSE, 0);

    item->card_box = event_box;
    item->image_widget = img;
    item->name_label = name_lbl;
    item->badge_label = badge;
    item->progress_bar = p_bar;
    item->progress_label = p_lbl;

    static const GtkTargetEntry drag_targets[] = {{"text/uri-list", 0, 0}};
    gtk_drag_source_set(event_box, GDK_BUTTON1_MASK, drag_targets, 1, GDK_ACTION_COPY);
    g_signal_connect(event_box, "drag-data-get", G_CALLBACK(on_card_drag_data_get), item);
    g_signal_connect(event_box, "button-press-event", G_CALLBACK(on_card_button_press), item);

    g_ptr_array_add(g_items, item);
    gtk_flow_box_insert(GTK_FLOW_BOX(g_flow_box), event_box, -1);
    gtk_widget_show_all(event_box);
    gtk_widget_hide(badge);
    gtk_widget_hide(p_bar);
    gtk_widget_hide(p_lbl);

    refresh_card_display(item);
    update_shelf_chrome();

    const char *bg = normalize_bg_mode(req_bg);
    const char *enh = normalize_enhance_mode(req_enh);
    const char *wm = normalize_watermark_mode(req_wm);
    const char *fmt = normalize_output_format(req_fmt);
    if (g_strcmp0(bg, "original") != 0 || g_strcmp0(enh, "off") != 0 ||
        g_strcmp0(wm, "off") != 0 || g_strcmp0(fmt, "png") != 0) {
        start_processing(item, bg, enh, wm, fmt, NULL);
    }
}

static void on_bg_btn_toggled(GtkToggleButton *btn, gpointer data) {
    if (g_updating_mode_ui || !gtk_toggle_button_get_active(btn)) return;
    const char *mode = (const char *)data;
    g_snprintf(g_current_bg_mode, sizeof(g_current_bg_mode), "%s", normalize_bg_mode(mode));
    sync_mode_buttons_ui();

    JsonBuilder *b = json_builder_new();
    json_builder_begin_object(b);
    json_builder_set_member_name(b, "type");
    json_builder_add_string_value(b, "BG_MODE_CHANGED");
    json_builder_set_member_name(b, "bgMode");
    json_builder_add_string_value(b, g_current_bg_mode);
    json_builder_end_object(b);
    send_json_builder(b);
    g_object_unref(b);
}

static void on_enh_btn_toggled(GtkToggleButton *btn, gpointer data) {
    if (g_updating_mode_ui || !gtk_toggle_button_get_active(btn)) return;
    const char *enh = (const char *)data;
    g_snprintf(g_current_enhance_mode, sizeof(g_current_enhance_mode), "%s", normalize_enhance_mode(enh));
    sync_mode_buttons_ui();

    JsonBuilder *b = json_builder_new();
    json_builder_begin_object(b);
    json_builder_set_member_name(b, "type");
    json_builder_add_string_value(b, "ENHANCE_MODE_CHANGED");
    json_builder_set_member_name(b, "enhanceMode");
    json_builder_add_string_value(b, g_current_enhance_mode);
    json_builder_end_object(b);
    send_json_builder(b);
    g_object_unref(b);
}

static void on_wm_btn_toggled(GtkToggleButton *btn, gpointer data) {
    if (g_updating_mode_ui || !gtk_toggle_button_get_active(btn)) return;
    g_snprintf(g_current_wm_mode, sizeof(g_current_wm_mode), "%s", normalize_watermark_mode((const char *)data));
    sync_mode_buttons_ui();

    JsonBuilder *b = json_builder_new();
    json_builder_begin_object(b);
    json_builder_set_member_name(b, "type");
    json_builder_add_string_value(b, "WATERMARK_MODE_CHANGED");
    json_builder_set_member_name(b, "watermarkMode");
    json_builder_add_string_value(b, g_current_wm_mode);
    json_builder_end_object(b);
    send_json_builder(b);
    g_object_unref(b);
}

static void on_fmt_btn_toggled(GtkToggleButton *btn, gpointer data) {
    if (g_updating_mode_ui || !gtk_toggle_button_get_active(btn)) return;
    g_snprintf(g_current_out_format, sizeof(g_current_out_format), "%s", normalize_output_format((const char *)data));
    sync_mode_buttons_ui();

    JsonBuilder *b = json_builder_new();
    json_builder_begin_object(b);
    json_builder_set_member_name(b, "type");
    json_builder_add_string_value(b, "OUTPUT_FORMAT_CHANGED");
    json_builder_set_member_name(b, "outputFormat");
    json_builder_add_string_value(b, g_current_out_format);
    json_builder_end_object(b);
    send_json_builder(b);
    g_object_unref(b);
}

static gboolean on_header_press(GtkWidget *w, GdkEventButton *ev, gpointer data) {
    (void)w; (void)data;
    if (ev->type == GDK_BUTTON_PRESS && ev->button == 1 && g_window) {
        gtk_window_begin_move_drag(GTK_WINDOW(g_window), (gint)ev->button, (gint)ev->x_root, (gint)ev->y_root, ev->time);
        return TRUE;
    }
    return FALSE;
}

static void on_clear_clicked(GtkButton *btn, gpointer data) {
    (void)btn; (void)data;
    clear_shelf_items();
}

static void on_close_clicked(GtkButton *btn, gpointer data) {
    (void)btn; (void)data;
    if (g_window) gtk_widget_hide(g_window);
}

static void on_shelf_drag_data_received(GtkWidget *w, GdkDragContext *ctx, gint x, gint y, GtkSelectionData *sel, guint info, guint time_val, gpointer data) {
    (void)w; (void)x; (void)y; (void)info; (void)data;
    gchar **uris = gtk_selection_data_get_uris(sel);
    if (uris) {
        for (int i = 0; uris[i]; i++) {
            gchar *path = g_filename_from_uri(uris[i], NULL, NULL);
            if (path) {
                add_file_to_shelf(path, g_current_bg_mode, g_current_enhance_mode, g_current_wm_mode, g_current_out_format);
                g_free(path);
            }
        }
        g_strfreev(uris);
        gtk_drag_finish(ctx, TRUE, FALSE, time_val);
        return;
    }
    gtk_drag_finish(ctx, FALSE, FALSE, time_val);
}

static void ensure_shelf_window(void) {
    if (!g_has_display || g_window) return;
    g_items = g_ptr_array_new();

    g_window = gtk_window_new(GTK_WINDOW_TOPLEVEL);
    gtk_window_set_title(GTK_WINDOW(g_window), "DragImage Estante");
    gtk_window_set_decorated(GTK_WINDOW(g_window), FALSE);
    gtk_window_set_keep_above(GTK_WINDOW(g_window), TRUE);
    gtk_window_set_skip_taskbar_hint(GTK_WINDOW(g_window), TRUE);
    gtk_window_set_default_size(GTK_WINDOW(g_window), 364, 404);
    g_signal_connect(g_window, "delete-event", G_CALLBACK(gtk_widget_hide_on_delete), NULL);

    GdkScreen *screen = gtk_widget_get_screen(g_window);
    GdkVisual *visual = gdk_screen_get_rgba_visual(screen);
    if (visual) gtk_widget_set_visual(g_window, visual);

    GtkCssProvider *css = gtk_css_provider_new();
    const char *style =
        "window, dialog { background-color: rgba(16, 18, 26, 0.90); border: 1px solid rgba(255,255,255,0.22); border-radius: 14px; color: #f8fafc; }"
        ".glass-card { background-color: rgba(255,255,255,0.07); border: 1px solid rgba(255,255,255,0.16); border-radius: 12px; }"
        ".mode-pill { background-color: rgba(255,255,255,0.08); color: #cbd5e1; border-radius: 999px; padding: 3px 8px; border: 1px solid rgba(255,255,255,0.12); font-size: 11px; font-weight: bold; }"
        ".mode-pill:checked { background-color: #0a84ff; color: #ffffff; border-color: rgba(255,255,255,0.35); }"
        ".enh-pill:checked { background-color: #28c150; color: #ffffff; }"
        ".accent-pill { background-color: #0a84ff; color: #ffffff; border-radius: 999px; font-weight: bold; padding: 3px 10px; }"
        ".remove-btn { background-color: rgba(255,69,58,0.88); color: #ffffff; border-radius: 999px; padding: 0px 5px; font-weight: bold; }"
        ".mode-badge { background-color: rgba(15,23,42,0.88); color: #f8fafc; border-radius: 6px; padding: 1px 5px; font-size: 9px; font-weight: bold; }"
        ".progress-label { background-color: rgba(9,10,15,0.75); color: #ffffff; border-radius: 6px; padding: 2px 6px; font-weight: bold; font-size: 10px; }"
        ".wm-hint { color: #94a3b8; font-size: 11px; }";
    gtk_css_provider_load_from_data(css, style, -1, NULL);
    gtk_style_context_add_provider_for_screen(screen, GTK_STYLE_PROVIDER(css), GTK_STYLE_PROVIDER_PRIORITY_APPLICATION);
    g_object_unref(css);

    GtkWidget *root_box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 6);
    gtk_container_set_border_width(GTK_CONTAINER(root_box), 10);
    gtk_container_add(GTK_CONTAINER(g_window), root_box);

    // Header
    GtkWidget *hdr_ev = gtk_event_box_new();
    g_signal_connect(hdr_ev, "button-press-event", G_CALLBACK(on_header_press), NULL);
    GtkWidget *hdr = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 6);
    gtk_container_add(GTK_CONTAINER(hdr_ev), hdr);
    gtk_box_pack_start(GTK_BOX(root_box), hdr_ev, FALSE, FALSE, 0);

    GtkWidget *title = gtk_label_new("DragImage");
    gtk_box_pack_start(GTK_BOX(hdr), title, FALSE, FALSE, 2);

    g_count_label = gtk_label_new("0");
    gtk_box_pack_start(GTK_BOX(hdr), g_count_label, FALSE, FALSE, 4);

    GtkWidget *spacer = gtk_label_new("");
    gtk_box_pack_start(GTK_BOX(hdr), spacer, TRUE, TRUE, 0);

    g_drag_all_btn = gtk_button_new_with_label("Todos");
    gtk_style_context_add_class(gtk_widget_get_style_context(g_drag_all_btn), "accent-pill");
    static const GtkTargetEntry drag_targets[] = {{"text/uri-list", 0, 0}};
    gtk_drag_source_set(g_drag_all_btn, GDK_BUTTON1_MASK, drag_targets, 1, GDK_ACTION_COPY);
    g_signal_connect(g_drag_all_btn, "drag-data-get", G_CALLBACK(on_drag_all_data_get), NULL);
    gtk_box_pack_start(GTK_BOX(hdr), g_drag_all_btn, FALSE, FALSE, 0);

    g_clear_btn = gtk_button_new_with_label("Limpiar");
    g_signal_connect(g_clear_btn, "clicked", G_CALLBACK(on_clear_clicked), NULL);
    gtk_box_pack_start(GTK_BOX(hdr), g_clear_btn, FALSE, FALSE, 0);

    GtkWidget *close_btn = gtk_button_new_with_label("×");
    gtk_style_context_add_class(gtk_widget_get_style_context(close_btn), "remove-btn");
    g_signal_connect(close_btn, "clicked", G_CALLBACK(on_close_clicked), NULL);
    gtk_box_pack_start(GTK_BOX(hdr), close_btn, FALSE, FALSE, 0);

    // Background mode row
    GtkWidget *bg_row = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 4);
    gtk_box_pack_start(GTK_BOX(root_box), bg_row, FALSE, FALSE, 0);
    const char *bg_lbls[3] = {"Original", "Blanco", "Sin fondo"};
    const char *bg_vals[3] = {"original", "white", "transparent"};
    for (int i = 0; i < 3; i++) {
        g_bg_btns[i] = i == 0 ? gtk_radio_button_new_with_label(NULL, bg_lbls[i])
                              : gtk_radio_button_new_with_label_from_widget(GTK_RADIO_BUTTON(g_bg_btns[0]), bg_lbls[i]);
        gtk_toggle_button_set_mode(GTK_TOGGLE_BUTTON(g_bg_btns[i]), FALSE);
        gtk_style_context_add_class(gtk_widget_get_style_context(g_bg_btns[i]), "mode-pill");
        g_signal_connect(g_bg_btns[i], "toggled", G_CALLBACK(on_bg_btn_toggled), (gpointer)bg_vals[i]);
        gtk_box_pack_start(GTK_BOX(bg_row), g_bg_btns[i], TRUE, TRUE, 0);
    }

    // Enhancer mode row
    GtkWidget *enh_row = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 4);
    gtk_box_pack_start(GTK_BOX(root_box), enh_row, FALSE, FALSE, 0);
    const char *enh_lbls[4] = {"IA Off", "1x", "2x", "4x"};
    const char *enh_vals[4] = {"off", "1x", "2x", "4x"};
    for (int i = 0; i < 4; i++) {
        g_enh_btns[i] = i == 0 ? gtk_radio_button_new_with_label(NULL, enh_lbls[i])
                               : gtk_radio_button_new_with_label_from_widget(GTK_RADIO_BUTTON(g_enh_btns[0]), enh_lbls[i]);
        gtk_toggle_button_set_mode(GTK_TOGGLE_BUTTON(g_enh_btns[i]), FALSE);
        gtk_style_context_add_class(gtk_widget_get_style_context(g_enh_btns[i]), "mode-pill");
        if (i > 0) gtk_style_context_add_class(gtk_widget_get_style_context(g_enh_btns[i]), "enh-pill");
        g_signal_connect(g_enh_btns[i], "toggled", G_CALLBACK(on_enh_btn_toggled), (gpointer)enh_vals[i]);
        gtk_box_pack_start(GTK_BOX(enh_row), g_enh_btns[i], TRUE, TRUE, 0);
    }

    // Watermark + output format row (two independent radio groups)
    GtkWidget *wf_row = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 4);
    gtk_box_pack_start(GTK_BOX(root_box), wf_row, FALSE, FALSE, 0);
    const char *wm_lbls[2] = {"Marca Off", "Marca Auto"};
    const char *wm_vals[2] = {"off", "auto"};
    const char *fmt_lbls[2] = {"PNG", "SVG"};
    const char *fmt_vals[2] = {"png", "svg"};
    for (int i = 0; i < 2; i++) {
        g_wm_btns[i] = i == 0 ? gtk_radio_button_new_with_label(NULL, wm_lbls[i])
                              : gtk_radio_button_new_with_label_from_widget(GTK_RADIO_BUTTON(g_wm_btns[0]), wm_lbls[i]);
        gtk_toggle_button_set_mode(GTK_TOGGLE_BUTTON(g_wm_btns[i]), FALSE);
        gtk_style_context_add_class(gtk_widget_get_style_context(g_wm_btns[i]), "mode-pill");
        g_signal_connect(g_wm_btns[i], "toggled", G_CALLBACK(on_wm_btn_toggled), (gpointer)wm_vals[i]);
        gtk_box_pack_start(GTK_BOX(wf_row), g_wm_btns[i], TRUE, TRUE, 0);
    }
    for (int i = 0; i < 2; i++) {
        g_fmt_btns[i] = i == 0 ? gtk_radio_button_new_with_label(NULL, fmt_lbls[i])
                               : gtk_radio_button_new_with_label_from_widget(GTK_RADIO_BUTTON(g_fmt_btns[0]), fmt_lbls[i]);
        gtk_toggle_button_set_mode(GTK_TOGGLE_BUTTON(g_fmt_btns[i]), FALSE);
        gtk_style_context_add_class(gtk_widget_get_style_context(g_fmt_btns[i]), "mode-pill");
        g_signal_connect(g_fmt_btns[i], "toggled", G_CALLBACK(on_fmt_btn_toggled), (gpointer)fmt_vals[i]);
        gtk_box_pack_start(GTK_BOX(wf_row), g_fmt_btns[i], TRUE, TRUE, 0);
    }

    // Scrollable card flow
    GtkWidget *scroll = gtk_scrolled_window_new(NULL, NULL);
    gtk_scrolled_window_set_policy(GTK_SCROLLED_WINDOW(scroll), GTK_POLICY_NEVER, GTK_POLICY_AUTOMATIC);
    gtk_box_pack_start(GTK_BOX(root_box), scroll, TRUE, TRUE, 0);

    GtkWidget *content_box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 4);
    gtk_container_add(GTK_CONTAINER(scroll), content_box);

    g_empty_label = gtk_label_new("Suelta imágenes aquí\no usa Alt+Clic / clic derecho en Chrome");
    gtk_label_set_justify(GTK_LABEL(g_empty_label), GTK_JUSTIFY_CENTER);
    gtk_box_pack_start(GTK_BOX(content_box), g_empty_label, TRUE, TRUE, 24);

    g_flow_box = gtk_flow_box_new();
    gtk_flow_box_set_selection_mode(GTK_FLOW_BOX(g_flow_box), GTK_SELECTION_NONE);
    gtk_flow_box_set_max_children_per_line(GTK_FLOW_BOX(g_flow_box), 3);
    gtk_box_pack_start(GTK_BOX(content_box), g_flow_box, FALSE, FALSE, 0);

    g_footer_label = gtk_label_new("Arrastra cualquier miniatura a tu editor favorito");
    gtk_label_set_ellipsize(GTK_LABEL(g_footer_label), PANGO_ELLIPSIZE_END);
    gtk_box_pack_start(GTK_BOX(root_box), g_footer_label, FALSE, FALSE, 0);

    gtk_drag_dest_set(g_window, GTK_DEST_DEFAULT_ALL, drag_targets, 1, GDK_ACTION_COPY);
    g_signal_connect(g_window, "drag-data-received", G_CALLBACK(on_shelf_drag_data_received), NULL);

    gtk_widget_show_all(root_box);
    sync_mode_buttons_ui();
    update_shelf_chrome();
}

typedef struct {
    char *type;
    char *path;
    char *bg_mode;
    char *enh_mode;
    char *wm_mode;
    char *out_format;
    int add_to_shelf;
    int show_shelf;
    int has_pos;
    int x;
    int y;
} UiCommand;

static void show_shelf_at(int has_pos, int x, int y) {
    ensure_shelf_window();
    if (!g_window) return;
    if (has_pos) {
        gtk_window_move(GTK_WINDOW(g_window), MAX(8, x + 18), MAX(8, y - 160));
    }
    gtk_widget_show(g_window);
    gtk_window_present(GTK_WINDOW(g_window));
}

static gboolean on_ui_command_idle(gpointer data) {
    UiCommand *c = (UiCommand *)data;
    if (g_strcmp0(c->type, "STAGE") == 0) {
        if (c->add_to_shelf) add_file_to_shelf(c->path, c->bg_mode, c->enh_mode, c->wm_mode, c->out_format);
        if (c->show_shelf) show_shelf_at(c->has_pos, c->x, c->y);
    } else if (g_strcmp0(c->type, "SHOW") == 0) {
        show_shelf_at(c->has_pos, c->x, c->y);
    } else if (g_strcmp0(c->type, "HIDE") == 0) {
        if (g_window) gtk_widget_hide(g_window);
    } else if (g_strcmp0(c->type, "TOGGLE") == 0) {
        if (g_window && gtk_widget_get_visible(g_window)) gtk_widget_hide(g_window);
        else show_shelf_at(c->has_pos, c->x, c->y);
    } else if (g_strcmp0(c->type, "CLEAR") == 0) {
        clear_shelf_items();
    } else if (g_strcmp0(c->type, "SYNC_MODES") == 0) {
        sync_mode_buttons_ui();
    } else if (g_strcmp0(c->type, "QUIT") == 0) {
        if (g_has_display) gtk_main_quit();
        else if (g_headless_loop) g_main_loop_quit(g_headless_loop);
    }
    g_free(c->type);
    g_free(c->path);
    g_free(c->bg_mode);
    g_free(c->enh_mode);
    g_free(c->wm_mode);
    g_free(c->out_format);
    g_free(c);
    return G_SOURCE_REMOVE;
}

static void dispatch_ui_cmd(UiCommand *c) {
    g_idle_add(on_ui_command_idle, c);
}

static void *stdio_reader_loop(void *arg) {
    (void)arg;
    while (1) {
        uint32_t le_len = 0;
        if (!read_exact(STDIN_FILENO, &le_len, 4)) break;
        uint32_t msg_len = GUINT32_FROM_LE(le_len);
        if (msg_len == 0 || msg_len > MAX_MESSAGE_BYTES) break;

        gchar *buf = g_malloc(msg_len + 1);
        if (!read_exact(STDIN_FILENO, buf, msg_len)) {
            g_free(buf);
            break;
        }
        buf[msg_len] = '\0';

        JsonParser *parser = json_parser_new();
        if (!json_parser_load_from_data(parser, buf, (gssize)msg_len, NULL)) {
            g_object_unref(parser);
            g_free(buf);
            continue;
        }
        g_free(buf);

        JsonNode *root = json_parser_get_root(parser);
        if (!root || !JSON_NODE_HOLDS_OBJECT(root)) {
            g_object_unref(parser);
            continue;
        }
        JsonObject *msg = json_node_get_object(root);
        const char *req_id = json_object_has_member(msg, "id") ? json_object_get_string_member(msg, "id") : "";
        const char *msg_type = json_object_has_member(msg, "type") ? json_object_get_string_member(msg, "type") : "";

        if (g_strcmp0(msg_type, "PING") == 0) {
            int force = json_object_has_member(msg, "forceCheck") && json_object_get_boolean_member(msg, "forceCheck");
            int py_ok = 0, deps_ok = 0;
            check_ai_readiness(force ? 1 : 0, &py_ok, &deps_ok);
            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, TRUE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, "PONG");
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_set_member_name(b, "version"); json_builder_add_string_value(b, "2.0.0");
            json_builder_set_member_name(b, "platform"); json_builder_add_string_value(b, "linux");
            json_builder_set_member_name(b, "bgMode"); json_builder_add_string_value(b, g_current_bg_mode);
            json_builder_set_member_name(b, "enhanceMode"); json_builder_add_string_value(b, g_current_enhance_mode);
            json_builder_set_member_name(b, "watermarkMode"); json_builder_add_string_value(b, g_current_wm_mode);
            json_builder_set_member_name(b, "outputFormat"); json_builder_add_string_value(b, g_current_out_format);
            json_builder_set_member_name(b, "pythonInstalled"); json_builder_add_boolean_value(b, py_ok ? TRUE : FALSE);
            json_builder_set_member_name(b, "bgAvailable"); json_builder_add_boolean_value(b, deps_ok ? TRUE : FALSE);
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
        } else if (g_strcmp0(msg_type, "INSTALL_AI_DEPS") == 0) {
            g_cached_deps_ready = 0;
            g_last_ai_check_us = 0;
            char *installer = find_installer_script();
            int launched = 0;
            if (installer) {
                const char *terms[] = { "x-terminal-emulator", "gnome-terminal", "konsole", "xfce4-terminal", "xterm", NULL };
                char *cmd = g_strdup_printf("bash '%s' --ai-only; echo; read -r -p 'Presiona Enter para cerrar...' _", installer);
                for (int i = 0; terms[i] != NULL; i++) {
                    char *term = g_find_program_in_path(terms[i]);
                    if (term) {
                        const char *flag = (g_strcmp0(terms[i], "gnome-terminal") == 0) ? "--" : "-e";
                        char *targv[] = { term, (char *)flag, "bash", "-c", cmd, NULL };
                        if (g_spawn_async(NULL, targv, NULL, G_SPAWN_DEFAULT, NULL, NULL, NULL, NULL)) {
                            launched = 1;
                            g_free(term);
                            break;
                        }
                        g_free(term);
                    }
                }
                g_free(cmd);
                g_free(installer);
            }
            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, launched ? TRUE : FALSE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, launched ? "AI_INSTALL_STARTED" : "AI_INSTALL_ERROR");
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            if (!launched) {
                json_builder_set_member_name(b, "error");
                json_builder_add_string_value(b, "No se encontro terminal o install-linux.sh");
            }
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
        } else if (g_strcmp0(msg_type, "SET_BG_MODE") == 0) {
            const char *m = json_object_has_member(msg, "bgMode") ? json_object_get_string_member(msg, "bgMode") : "";
            g_snprintf(g_current_bg_mode, sizeof(g_current_bg_mode), "%s", normalize_bg_mode(m));
            if (json_object_has_member(msg, "enhanceMode")) {
                const char *em = json_object_get_string_member(msg, "enhanceMode");
                if (em && *em) g_snprintf(g_current_enhance_mode, sizeof(g_current_enhance_mode), "%s", normalize_enhance_mode(em));
            }
            UiCommand *c = g_new0(UiCommand, 1);
            c->type = g_strdup("SYNC_MODES");
            dispatch_ui_cmd(c);

            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, TRUE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, "BG_MODE_SET");
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_set_member_name(b, "bgMode"); json_builder_add_string_value(b, g_current_bg_mode);
            json_builder_set_member_name(b, "enhanceMode"); json_builder_add_string_value(b, g_current_enhance_mode);
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
        } else if (g_strcmp0(msg_type, "SET_ENHANCE_MODE") == 0) {
            const char *em = json_object_has_member(msg, "enhanceMode") ? json_object_get_string_member(msg, "enhanceMode") : "";
            g_snprintf(g_current_enhance_mode, sizeof(g_current_enhance_mode), "%s", normalize_enhance_mode(em));
            UiCommand *c = g_new0(UiCommand, 1);
            c->type = g_strdup("SYNC_MODES");
            dispatch_ui_cmd(c);

            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, TRUE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, "ENHANCE_MODE_SET");
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_set_member_name(b, "enhanceMode"); json_builder_add_string_value(b, g_current_enhance_mode);
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
        } else if (g_strcmp0(msg_type, "SET_WATERMARK_MODE") == 0) {
            const char *wm = json_object_has_member(msg, "watermarkMode") ? json_object_get_string_member(msg, "watermarkMode") : "";
            g_snprintf(g_current_wm_mode, sizeof(g_current_wm_mode), "%s", normalize_watermark_mode(wm));
            UiCommand *c = g_new0(UiCommand, 1);
            c->type = g_strdup("SYNC_MODES");
            dispatch_ui_cmd(c);

            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, TRUE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, "WATERMARK_MODE_SET");
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_set_member_name(b, "watermarkMode"); json_builder_add_string_value(b, g_current_wm_mode);
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
        } else if (g_strcmp0(msg_type, "SET_OUTPUT_FORMAT") == 0) {
            const char *fmt = json_object_has_member(msg, "outputFormat") ? json_object_get_string_member(msg, "outputFormat") : "";
            g_snprintf(g_current_out_format, sizeof(g_current_out_format), "%s", normalize_output_format(fmt));
            UiCommand *c = g_new0(UiCommand, 1);
            c->type = g_strdup("SYNC_MODES");
            dispatch_ui_cmd(c);

            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, TRUE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, "OUTPUT_FORMAT_SET");
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_set_member_name(b, "outputFormat"); json_builder_add_string_value(b, g_current_out_format);
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
        } else if (g_strcmp0(msg_type, "STAGE_FILE") == 0) {
            const char *filename = json_object_has_member(msg, "filename") ? json_object_get_string_member(msg, "filename") : "imagen.png";
            const char *b64 = json_object_has_member(msg, "base64") ? json_object_get_string_member(msg, "base64") : "";
            int add_to_shelf = json_object_has_member(msg, "addToShelf") ? json_object_get_boolean_member(msg, "addToShelf") : 1;
            int show_shelf = json_object_has_member(msg, "showShelf") ? json_object_get_boolean_member(msg, "showShelf") : 0;
            const char *rb = json_object_has_member(msg, "bgMode") ? json_object_get_string_member(msg, "bgMode") : "";
            const char *re = json_object_has_member(msg, "enhanceMode") ? json_object_get_string_member(msg, "enhanceMode") : "";
            const char *eff_bg = (rb && *rb) ? normalize_bg_mode(rb) : g_current_bg_mode;
            const char *eff_enh = (re && *re) ? normalize_enhance_mode(re) : g_current_enhance_mode;
            const char *rw = json_object_has_member(msg, "watermarkMode") ? json_object_get_string_member(msg, "watermarkMode") : "";
            const char *rf = json_object_has_member(msg, "outputFormat") ? json_object_get_string_member(msg, "outputFormat") : "";
            const char *eff_wm = (rw && *rw) ? normalize_watermark_mode(rw) : g_current_wm_mode;
            const char *eff_fmt = (rf && *rf) ? normalize_output_format(rf) : g_current_out_format;

            gsize raw_len = 0;
            guchar *raw = g_base64_decode(b64, &raw_len);
            char *staged = stage_file_to_temp(filename, raw, raw_len);
            g_free(raw);

            if (!staged) {
                JsonBuilder *b = json_builder_new();
                json_builder_begin_object(b);
                json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, FALSE);
                json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
                json_builder_set_member_name(b, "error"); json_builder_add_string_value(b, "Archivo invalido");
                json_builder_end_object(b);
                send_json_builder(b);
                g_object_unref(b);
                g_object_unref(parser);
                continue;
            }

            if (add_to_shelf || show_shelf) {
                UiCommand *c = g_new0(UiCommand, 1);
                c->type = g_strdup("STAGE");
                c->path = g_strdup(staged);
                c->bg_mode = g_strdup(eff_bg);
                c->enh_mode = g_strdup(eff_enh);
                c->wm_mode = g_strdup(eff_wm);
                c->out_format = g_strdup(eff_fmt);
                c->add_to_shelf = add_to_shelf;
                c->show_shelf = show_shelf;
                if (json_object_has_member(msg, "x") && json_object_has_member(msg, "y") &&
                    !json_object_get_null_member(msg, "x") && !json_object_get_null_member(msg, "y")) {
                    c->has_pos = 1;
                    c->x = (int)json_object_get_int_member(msg, "x");
                    c->y = (int)json_object_get_int_member(msg, "y");
                }
                dispatch_ui_cmd(c);
            }

            int processing = (g_strcmp0(eff_bg, "original") != 0 || g_strcmp0(eff_enh, "off") != 0 ||
                              g_strcmp0(eff_wm, "off") != 0 || g_strcmp0(eff_fmt, "png") != 0) && is_bg_available();
            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, TRUE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, "STAGED");
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_set_member_name(b, "path"); json_builder_add_string_value(b, staged);
            json_builder_set_member_name(b, "bgMode"); json_builder_add_string_value(b, eff_bg);
            json_builder_set_member_name(b, "enhanceMode"); json_builder_add_string_value(b, eff_enh);
            json_builder_set_member_name(b, "watermarkMode"); json_builder_add_string_value(b, eff_wm);
            json_builder_set_member_name(b, "outputFormat"); json_builder_add_string_value(b, eff_fmt);
            json_builder_set_member_name(b, "processing"); json_builder_add_boolean_value(b, processing);
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
            g_free(staged);
        } else if (g_strcmp0(msg_type, "SHOW_SHELF") == 0 || g_strcmp0(msg_type, "HIDE_SHELF") == 0 ||
                   g_strcmp0(msg_type, "TOGGLE_SHELF") == 0 || g_strcmp0(msg_type, "CLEAR_SHELF") == 0) {
            const char *cmd_kind = "CLEAR";
            const char *reply_type = "SHELF_CLEARED";
            if (g_strcmp0(msg_type, "SHOW_SHELF") == 0) { cmd_kind = "SHOW"; reply_type = "SHELF_SHOWN"; }
            else if (g_strcmp0(msg_type, "HIDE_SHELF") == 0) { cmd_kind = "HIDE"; reply_type = "SHELF_HIDDEN"; }
            else if (g_strcmp0(msg_type, "TOGGLE_SHELF") == 0) { cmd_kind = "TOGGLE"; reply_type = "SHELF_TOGGLED"; }

            UiCommand *c = g_new0(UiCommand, 1);
            c->type = g_strdup(cmd_kind);
            if (json_object_has_member(msg, "x") && json_object_has_member(msg, "y") &&
                !json_object_get_null_member(msg, "x") && !json_object_get_null_member(msg, "y")) {
                c->has_pos = 1;
                c->x = (int)json_object_get_int_member(msg, "x");
                c->y = (int)json_object_get_int_member(msg, "y");
            }
            dispatch_ui_cmd(c);

            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, TRUE);
            json_builder_set_member_name(b, "type"); json_builder_add_string_value(b, reply_type);
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_end_object(b);
            send_json_builder(b);
            g_object_unref(b);
        } else {
            JsonBuilder *b = json_builder_new();
            json_builder_begin_object(b);
            json_builder_set_member_name(b, "ok"); json_builder_add_boolean_value(b, FALSE);
            json_builder_set_member_name(b, "id"); json_builder_add_string_value(b, req_id);
            json_builder_set_member_name(b, "error"); json_builder_add_string_value(b, "unknown_type");
            json_builder_end_object(b);
            send_json_builder(b);
        }

        g_object_unref(parser);
    }

    pthread_mutex_lock(&g_queue_lock);
    g_shutting_down = 1;
    pthread_cond_broadcast(&g_queue_cond);
    pthread_mutex_unlock(&g_queue_lock);

    UiCommand *q = g_new0(UiCommand, 1);
    q->type = g_strdup("QUIT");
    dispatch_ui_cmd(q);
    return NULL;
}

int main(int argc, char **argv) {
    g_has_display = gtk_init_check(&argc, &argv) ? 1 : 0;
#ifdef DRAGIMAGE_DEBUG
    {
        GdkRectangle r = {10, 10, 20, 10}, v = {0, 0, 100, 50};
        int o[4];
        gboolean ok = view_rect_to_image_rect(&r, &v, 400, 200, o);
        g_assert(ok && o[0] == 40 && o[1] == 40 && o[2] == 80 && o[3] == 40);
        (void)ok;
    }
#endif

    pthread_t reader_thread;
    pthread_create(&reader_thread, NULL, stdio_reader_loop, NULL);

    if (g_has_display) {
        gtk_main();
    } else {
        g_headless_loop = g_main_loop_new(NULL, FALSE);
        g_main_loop_run(g_headless_loop);
        g_main_loop_unref(g_headless_loop);
    }

    pthread_join(reader_thread, NULL);
    if (g_worker_thread_started) {
        pthread_join(g_worker_thread, NULL);
    }
    return 0;
}
