// Single-episode playback lookup using the SDK version pinned by MyHongguo.
// Protected cenc-aes-ctr episodes also return the content key derived from
// the playback model; the desktop app decrypts them locally with FFmpeg.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"time"

	"github.com/beilunyang/openhongguo/adapters/filestore"
	"github.com/beilunyang/openhongguo/adapters/httptransport"
	"github.com/beilunyang/openhongguo/sdk"
	"github.com/beilunyang/openhongguo/sdk/model"
)

type result struct {
	ID     string `json:"id"`
	Status string `json:"status"`
	URL    string `json:"url,omitempty"`
	Audio  string `json:"audio,omitempty"`
	Key    string `json:"key,omitempty"`
}

func validKey(key string) bool {
	if len(key) != 32 && len(key) != 64 {
		return false
	}
	for _, c := range key {
		if (c < '0' || c > '9') && (c < 'a' || c > 'f') {
			return false
		}
	}
	return true
}

// pick selects the highest-bitrate single-file representation. DASH/HLS
// segmented sources need a remuxing proxy and are left to the caller.
func pick(pb *model.Playback, protected bool) (model.Stream, bool) {
	var best model.Stream
	found := false
	for _, s := range pb.Streams {
		if s.URL == "" || s.HLS || s.Dash {
			continue
		}
		if protected {
			if !s.Protected || !strings.EqualFold(s.Encryption, "cenc-aes-ctr") {
				continue
			}
		} else if s.Protected || s.Encryption != "" || pb.AudioURL != "" {
			continue
		}
		if !found || s.Bitrate > best.Bitrate {
			best, found = s, true
		}
	}
	return best, found
}

func main() {
	dir := os.Getenv("OHG_CONFIG_DIR")
	if len(os.Args) != 2 || dir == "" {
		os.Exit(2)
	}
	client, err := sdk.NewClient(sdk.Options{
		Transport: httptransport.New(), ProfileStore: filestore.New(filepath.Join(dir, "playback.json")),
		RetryAttempts: 2,
	})
	if err != nil {
		os.Exit(1)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	out := result{ID: os.Args[1], Status: "failed"}
	p, err := client.ResolvePlayback(ctx, out.ID, sdk.PlaybackOptions{})
	switch {
	case errors.Is(err, sdk.ErrAnonymousLimited):
		out.Status = "empty"
	case err != nil && !errors.Is(err, sdk.ErrDRMProtected):
		out.Status = "failed"
	case p == nil || p.EpisodeID != out.ID:
		out.Status = "failed"
	case p.Protected:
		out.Status = "protected"
		key, err := sdk.ContentKey(p)
		if err == nil && validKey(key.Hex) {
			if stream, ok := pick(p, true); ok {
				out.URL, out.Audio, out.Key = stream.URL, p.AudioURL, key.Hex
			}
		}
	default:
		if stream, ok := pick(p, false); ok {
			out.Status, out.URL = "file", stream.URL
		} else {
			out.Status = "unavailable"
		}
	}
	if json.NewEncoder(os.Stdout).Encode(out) != nil {
		os.Exit(1)
	}
}
