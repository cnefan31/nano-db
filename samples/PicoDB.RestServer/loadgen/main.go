// loadgen: hey-style HTTP/1.1 keep-alive load generator with RANDOM per-request URLs / bodies.
// hey can only hit one fixed URL, which makes DELETE test the 404 path and GET hit one hot row.
// Usage:
//   loadgen -n 20000 -c 50 -mode point_get -base http://127.0.0.1:18090 [-pool 10000]
//   -mode point_get|update|delete|mixed|health|batch10
package main

import (
	"bytes"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"math/rand"
	"net/http"
	"sort"
	"sync"
	"sync/atomic"
	"time"
)

func main() {
	n := flag.Int("n", 20000, "total requests")
	c := flag.Int("c", 50, "concurrency")
	mode := flag.String("mode", "point_get", "point_get|update|delete|mixed|health|batch10")
	base := flag.String("base", "http://127.0.0.1:18090", "base URL")
	pool := flag.Int("pool", 10000, "initial seeded row count (ids 1..pool)")
	flag.Parse()

	client := &http.Client{
		Transport: &http.Transport{
			MaxIdleConns:        *c * 2,
			MaxIdleConnsPerHost: *c * 2,
			MaxConnsPerHost:     *c,
			IdleConnTimeout:     90 * time.Second,
		},
		Timeout: 30 * time.Second,
	}

	// delete: prepare real ids via server helper
	var ids []int
	if *mode == "delete" {
		resp, err := client.Get(fmt.Sprintf("%s/api/bench/prepare?count=%d", *base, *n))
		if err != nil || resp.StatusCode != 200 {
			panic(fmt.Sprintf("prepare failed: %v", err))
		}
		var body struct {
			Ids []int `json:"ids"`
		}
		b, _ := io.ReadAll(resp.Body)
		resp.Body.Close()
		if err := json.Unmarshal(b, &body); err != nil {
			panic(err)
		}
		ids = body.Ids
	}

	var next atomic.Int64
	per := int64(*n / *c)
	var wg sync.WaitGroup
	var codes sync.Map // int -> *atomic.Int64
	var latMu sync.Mutex
	allLat := make([]float64, 0, *n)

	t0 := time.Now()
	for w := 0; w < *c; w++ {
		wg.Add(1)
		go func(wid int) {
			defer wg.Done()
			rng := rand.New(rand.NewSource(int64(1000 + wid)))
			lat := make([]float64, 0, per)
			for i := int64(0); i < per; i++ {
				var method, url string
				var body io.Reader
				switch *mode {
				case "point_get":
					method, url = "GET", fmt.Sprintf("%s/api/items/%d", *base, 1+rng.Intn(*pool))
				case "update":
					id := 1 + rng.Intn(*pool)
					method = "PUT"
					url = fmt.Sprintf("%s/api/items/%d", *base, id)
					b := []byte(fmt.Sprintf(`{"name":"u-%d-%d","age":%d,"category":"alpha","payload":"upd"}`, wid, i, 18+(int(i)+wid)%63))
					body = bytes.NewReader(b)
				case "delete":
					idx := int(next.Add(1) - 1)
					method = "DELETE"
					url = fmt.Sprintf("%s/api/items/%d", *base, ids[idx])
				case "mixed":
					if rng.Float64() < 0.8 {
						method, url = "GET", fmt.Sprintf("%s/api/items/%d", *base, 1+rng.Intn(*pool))
					} else {
						method = "POST"
						url = *base + "/api/items"
						body = bytes.NewReader([]byte(`{"name":"mix","age":33,"category":"alpha","payload":"m"}`))
					}
				case "health":
					method, url = "GET", *base+"/api/health"
				case "batch10":
					method = "POST"
					url = *base + "/api/items/batch"
					body = bytes.NewReader([]byte(`{"items":[{"name":"b1","age":20},{"name":"b2","age":21},{"name":"b3","age":22},{"name":"b4","age":23},{"name":"b5","age":24},{"name":"b6","age":25},{"name":"b7","age":26},{"name":"b8","age":27},{"name":"b9","age":28},{"name":"b10","age":29}]}`))
				}
				ts := time.Now()
				req, _ := http.NewRequest(method, url, body)
				if body != nil {
					req.Header.Set("Content-Type", "application/json")
				}
				r, err := client.Do(req)
				if err != nil {
					k := -1
					v, _ := codes.LoadOrStore(k, &atomic.Int64{})
					v.(*atomic.Int64).Add(1)
					continue
				}
				io.Copy(io.Discard, r.Body)
				r.Body.Close()
				lat = append(lat, float64(time.Since(ts).Nanoseconds())/1e6)
				v, _ := codes.LoadOrStore(r.StatusCode, &atomic.Int64{})
				v.(*atomic.Int64).Add(1)
			}
			latMu.Lock()
			allLat = append(allLat, lat...)
			latMu.Unlock()
		}(w)
	}
	wg.Wait()
	elapsed := time.Since(t0).Seconds()

	sort.Float64s(allLat)
	pct := func(p float64) float64 {
		if len(allLat) == 0 {
			return 0
		}
		return allLat[int(p*float64(len(allLat)-1))]
	}
	status := map[string]int64{}
	codes.Range(func(k, v any) bool {
		status[fmt.Sprint(k)] = v.(*atomic.Int64).Load()
		return true
	})
	res := map[string]any{
		"mode": *mode, "concurrency": *c,
		"requests": len(allLat), "elapsed_sec": elapsed,
		"ops_per_sec": float64(len(allLat)) / elapsed,
		"p50_ms": pct(0.50), "p95_ms": pct(0.95), "p99_ms": pct(0.99),
		"status_counts": status,
	}
	b, _ := json.Marshal(res)
	fmt.Println(string(b))
}
