// Сверлильный узел. Arduino Uno / Nano (ATmega328P, 16 МГц)
//
//   подача:   шаговик через TMC2209 в режиме STEP/DIR (EN на D9, микрошаг - перемычки MS1/MS2, ток - Vref)
//   шпиндель: коллекторный мотор через BTS7960 (HW-039), R_EN и L_EN на VCC модуля
//   усилие:   ADS1220 (CJMCU-1220) по SPI, CS на GND; тензомост 1 на AIN0-AIN1, тензомост 2 на AIN2-AIN3
//   концевик: оптический, со стороны отвода; ноль подачи = концевик + отскок (BACKOFF)
//
//   STEP D4, DIR D8, EN D9 (LOW = включён), концевик D3, RPWM D5, LPWM D6, DRDY D2, SCK D13, MISO(DOUT) D12, MOSI(DIN) D11
//
// Связь: 250000 бод, текстовые строки с '\n'. Список команд - HELP (и в конце файла).
// Положительное направление подачи - от концевика к детали (вглубь).

#include <SPI.h>

#if !defined(__AVR_ATmega328P__)
#error "Прошивка рассчитана на ATmega328P (Uno/Nano): пины STEP/DIR/концевик записаны через порты"
#endif

#define PIN_STEP 4   // PD4
#define PIN_DIR  8   // PB0
#define PIN_EN   9   // EN TMC2209, LOW = драйвер включён (мотор держит)
#define PIN_END  3   // PD3
#define PIN_RPWM 5
#define PIN_LPWM 6
#define PIN_DRDY 2
#define PIN_SS   10  // не подключён, но для SPI-мастера должен быть выходом

#define ISR_HZ   20000UL   // частота прерывания генератора шагов
#define MAX_SPS  12000.0f  // предел частоты шагов

// ---------------- настройки (команда SET; ПК отправляет их при подключении) ----------------
float spm      = 800.0f;  // шагов на мм подачи
float vmax     = 5.0f;    // мм/с - быстрые перемещения и отвод
float acc      = 20.0f;   // мм/с^2
float travel   = 100.0f;   // рабочий ход от нуля, мм (программный предел)
float home_v   = 3.0f;    // мм/с - поиск концевика
float backoff  = 1.0f;    // мм - отъезд от концевика, там ноль
bool  end_inv  = false;   // false: концевик сработал = HIGH
bool  dir_inv  = false;   // инверсия направления подачи
float k_ch[2]  = {1.0f, 1.0f}; // единиц усилия на отсчёт АЦП (ПК задаёт граммы; 1 - усилие в отсчётах)
float f_limit  = 0.0f;    // предел суммарного усилия при сверлении, в единицах K (граммы) (0 - выкл)
float bt_drop  = 0.0f;    // провал: доля падения усилия от пика (0 - выкл), например 0.5
float bt_min   = 0.0f;    // провал ищется только после пика больше этого, в единицах K (граммы)
unsigned int dwell_ms = 200;   // выдержка на глубине
unsigned int spin_ms  = 300;   // разгон шпинделя 0 -> 255
unsigned int wd_ms    = 0;     // сторожевой таймер связи, мс (0 - выкл; ПК включает при подключении)
uint8_t ads_dr        = 4;     // АЦП: 0..6 = 20,45,90,175,330,600,1000 выборок/с
unsigned int telem_ms = 20;    // период телеметрии

// ---------------- генератор шагов (прерывание Timer1) ----------------
volatile long     pos_steps = 0;
volatile long     tgt_steps = 0;
volatile uint32_t phase_inc = 0;
volatile int8_t   step_dir  = 0;
volatile bool     end_guard = true;   // не шагать назад при сработавшем концевике
volatile bool     end_hit   = false;
volatile uint8_t  end_cnt   = 0;      // антидребезг концевика, тактов прерывания
volatile bool     end_inv_v = false;

static inline bool end_raw() { return ((PIND & _BV(3)) != 0) != end_inv_v; }

ISR(TIMER1_COMPA_vect)
{
  static uint32_t phase = 0;
  if (end_raw()) { if (end_cnt < 255) end_cnt++; } else end_cnt = 0;
  if (step_dir == 0) return;
  uint32_t p = phase + phase_inc;
  bool carry = p < phase;
  phase = p;
  if (!carry) return;
  if (step_dir > 0) {
    if (pos_steps >= tgt_steps) return;
  } else {
    if (pos_steps <= tgt_steps) return;
    if (end_guard && end_cnt >= 4) { end_hit = true; return; }
  }
  PORTD |= _BV(4);
  pos_steps += step_dir;
  __asm__ __volatile__("nop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n\t");
  PORTD &= ~_BV(4);
}

long getPos()        { noInterrupts(); long p = pos_steps; interrupts(); return p; }
long getTgt()        { noInterrupts(); long t = tgt_steps; interrupts(); return t; }
void setTarget(long t){ noInterrupts(); tgt_steps = t; interrupts(); }
void setPos(long p)  { noInterrupts(); pos_steps = p; tgt_steps = p; interrupts(); }
long mm2st(float mm) { return lround(mm * spm); }
bool endActive()     { return end_cnt >= 4; }

// ---------------- планировщик движения (1 кГц в loop) ----------------
float v = 0;              // текущая скорость, мм/с, со знаком
float vlim = 5;           // предел скорости текущего движения
bool  has_pend = false;   // новая цель позади по ходу: сначала тормозим
long  pend_tgt = 0;
bool  homed = false;
bool  motor_on = false;

void motorEnable(bool on)
{
  motor_on = on;
  digitalWrite(PIN_EN, on ? LOW : HIGH);
  if (on) delay(2);
}

void applySpeed()
{
  float sps = fabs(v) * spm;
  if (sps > MAX_SPS) sps = MAX_SPS;
  uint32_t inc = (uint32_t)(sps * (4294967296.0f / ISR_HZ));
  int8_t d = v > 0 ? 1 : (v < 0 ? -1 : 0);
  if (d != 0) {
    bool hi = (d > 0) != dir_inv;
    if (hi) PORTB |= _BV(0); else PORTB &= ~_BV(0);
  }
  noInterrupts(); phase_inc = inc; step_dir = d; interrupts();
}

long clampTgt(long t)
{
  if (!homed) return t;
  long hi = mm2st(travel);
  if (t < 0) t = 0;
  if (t > hi) t = hi;
  return t;
}

void hardStop()
{
  noInterrupts(); step_dir = 0; phase_inc = 0; tgt_steps = pos_steps; interrupts();
  v = 0; has_pend = false;
}

void softStop()
{
  long p = getPos();
  has_pend = false;
  if (v == 0) { setTarget(p); return; }
  float d = v * v / (2.0f * acc);
  long s = (long)ceil(d * spm) + 1;
  setTarget(clampTgt(v > 0 ? p + s : p - s));
}

void moveTo(long t, float vl)
{
  vlim = vl;
  long p = getPos();
  if (v != 0 && ((t - p) > 0) != (v > 0)) { softStop(); pend_tgt = t; has_pend = true; return; }
  has_pend = false;
  setTarget(t);
}

bool motionDone() { return !has_pend && v == 0 && getPos() == getTgt(); }

void motionTick(float dt)
{
  long p = getPos(), t = getTgt();
  if (has_pend && v == 0) { setTarget(pend_tgt); t = pend_tgt; has_pend = false; }
  long ds = t - p;
  float vd = 0;
  if (ds != 0) {
    vd = sqrt(2.0f * acc * fabs(ds / spm));
    if (vd > vlim) vd = vlim;
    if (ds < 0) vd = -vd;
  }
  float dv = acc * dt;
  if (v < vd) { v += dv; if (v > vd) v = vd; }
  else if (v > vd) { v -= dv; if (v < vd) v = vd; }
  applySpeed();
}

// ---------------- шпиндель (BTS7960) ----------------
int   pwm_target = 0;
float pwm_cur = 0;
int   pwm_out = 0;

void applyPwm(int p)
{
  if (p == pwm_out) return;
  pwm_out = p;
  if (p > 0)      { analogWrite(PIN_LPWM, 0); analogWrite(PIN_RPWM, p); }
  else if (p < 0) { analogWrite(PIN_RPWM, 0); analogWrite(PIN_LPWM, -p); }
  else            { analogWrite(PIN_RPWM, 0); analogWrite(PIN_LPWM, 0); }
}

void spindleTick(float dt)
{
  if (spin_ms == 0) pwm_cur = pwm_target;
  else {
    float d = 255.0f * dt * 1000.0f / spin_ms;
    if (pwm_cur < pwm_target) { pwm_cur += d; if (pwm_cur > pwm_target) pwm_cur = pwm_target; }
    else if (pwm_cur > pwm_target) { pwm_cur -= d; if (pwm_cur < pwm_target) pwm_cur = pwm_target; }
  }
  applyPwm((int)pwm_cur);
}

void spindleOffNow() { pwm_target = 0; pwm_cur = 0; applyPwm(0); }

// ---------------- АЦП ADS1220 ----------------
SPISettings adsSpi(250000, MSBFIRST, SPI_MODE1);   // медленно - устойчиво на длинном кабеле
bool ads_ok = false, ads_busy = false;
uint8_t ads_rb[4];
bool ads_hold = false;           // команда LINE: SPI отключён на время замера             // регистры, прочитанные после записи (диагностика)
uint8_t ads_ch = 0;
unsigned long ads_t0 = 0, ads_retry_t = 0;
long raw[2] = {0, 0}, off[2] = {0, 0};
float fch[2] = {0, 0}, ftot = 0, fflt = 0;
bool taring = false;
long tare_sum[2]; uint8_t tare_cnt[2];

void adsCmd(uint8_t c)            { SPI.beginTransaction(adsSpi); SPI.transfer(c); SPI.endTransaction(); }
void adsWreg(uint8_t r, uint8_t x){ SPI.beginTransaction(adsSpi); SPI.transfer(0x40 | (r << 2)); SPI.transfer(x); SPI.endTransaction(); }
uint8_t adsRreg(uint8_t r)
{
  SPI.beginTransaction(adsSpi); SPI.transfer(0x20 | (r << 2)); uint8_t x = SPI.transfer(0xFF); SPI.endTransaction();
  return x;
}
long adsRead()
{
  SPI.beginTransaction(adsSpi);
  uint32_t b0 = SPI.transfer(0xFF), b1 = SPI.transfer(0xFF), b2 = SPI.transfer(0xFF);
  SPI.endTransaction();
  long x = (long)((b0 << 16) | (b1 << 8) | b2);
  if (x & 0x800000L) x |= 0xFF000000L;
  return x;
}

uint8_t adsReg1() { return (uint8_t)((ads_dr & 7) << 5); }  // нормальный режим, однократное преобразование

void adsInit()
{
  adsCmd(0x06);                 // RESET
  delay(2);
  adsWreg(0, 0x0E);             // AIN0-AIN1, усиление 128, PGA включён
  adsWreg(1, adsReg1());
  adsWreg(2, 0xC0);             // опора = питание AVDD-AVSS (ратиометрически с питанием мостов)
  adsWreg(3, 0x00);             // DRDY на отдельном выводе
  for (uint8_t i = 0; i < 4; i++) ads_rb[i] = adsRreg(i);
  ads_ok = ads_rb[0] == 0x0E && ads_rb[1] == adsReg1() && ads_rb[2] == 0xC0 && ads_rb[3] == 0x00;
  ads_busy = false;
  ads_ch = 0;
}

// линия после разряда в 0 и после заряда в 1, без подтяжки: "после0/после1"
String lineProbe(uint8_t pin)
{
  pinMode(pin, OUTPUT); digitalWrite(pin, LOW);  delayMicroseconds(20);
  pinMode(pin, INPUT);  delayMicroseconds(300); int a = digitalRead(pin);
  pinMode(pin, OUTPUT); digitalWrite(pin, HIGH); delayMicroseconds(20);
  pinMode(pin, INPUT);  delayMicroseconds(300); int b = digitalRead(pin);
  return String(a) + "/" + String(b);
}

// диагностика: что вернулось из регистров и что на линиях
void adsDiag()
{
  adsInit();
  Serial.print(F("ADC ok=")); Serial.print(ads_ok ? 1 : 0);
  Serial.print(F(" read:"));
  for (uint8_t i = 0; i < 4; i++) { Serial.print(F(" r")); Serial.print(i); Serial.print('='); Serial.print(ads_rb[i], HEX); }
  Serial.print(F(" (need r0=E r1=")); Serial.print(adsReg1(), HEX); Serial.print(F(" r2=C0 r3=0)"));
  Serial.print(F(" DRDY=")); Serial.print(digitalRead(PIN_DRDY));
  // кто держит линию: разряжаем в 0, потом заряжаем в 1 и смотрим, вернётся ли сама (без подтяжки)
  //   1/1 - держится в 1 (её тянут вверх),  0/0 - держится в 0 (её тянут вниз),  0/1 - висит в воздухе
  SPI.end();
  Serial.print(F(" DOUT(D12)=")); Serial.print(lineProbe(12));
  Serial.print(F(" DRDY(D2)="));  Serial.print(lineProbe(PIN_DRDY));
  pinMode(PIN_DRDY, INPUT_PULLUP);
  SPI.begin();
  Serial.println();
  if (!ads_ok) {
    if (ads_rb[0] == 0 && ads_rb[1] == 0 && ads_rb[2] == 0 && ads_rb[3] == 0) Serial.println(F("ADC hint: all 00 - no answer on MISO(D12): DOUT wire, ADC power/GND, MISO/MOSI swapped?"));
    else if (ads_rb[0] == 0xFF && ads_rb[1] == 0xFF && ads_rb[2] == 0xFF && ads_rb[3] == 0xFF) Serial.println(F("ADC hint: all FF - MISO(D12) stuck high: DOUT wire, MISO/MOSI swapped, ADC not powered?"));
    else Serial.println(F("ADC hint: answer present but wrong - SCK/MOSI wire, CS not at GND, noise on SCK?"));
  }
}

// ручной (программный) SPI, режим 1: DIN защёлкивается АЦП по спаду SCLK, DOUT меняется по фронту
uint8_t bbXfer(uint8_t sck, uint8_t mosi, uint8_t out, uint16_t half_us)
{
  uint8_t in = 0;
  for (int8_t i = 7; i >= 0; i--) {
    digitalWrite(mosi, (out >> i) & 1);
    delayMicroseconds(half_us);
    digitalWrite(sck, HIGH);
    delayMicroseconds(half_us);
    in = (in << 1) | (digitalRead(12) ? 1 : 0);
    digitalWrite(sck, LOW);
  }
  return in;
}

// перебор: SCK/MOSI как в схеме и переставленные, быстрый и медленный такт.
// После RESET регистры ADS1220 = 00 00 00 00, затем пишем в r1 0x60 и читаем обратно.
void adsScan()
{
  SPI.end();
  const uint8_t sck_pins[2] = {13, 11}, mosi_pins[2] = {11, 13};
  const uint16_t halfs[2] = {20, 200};
  bool found = false;
  for (uint8_t sw = 0; sw < 2; sw++) {
    for (uint8_t h = 0; h < 2; h++) {
      uint8_t sck = sck_pins[sw], mosi = mosi_pins[sw];
      pinMode(12, INPUT);
      pinMode(sck, OUTPUT); digitalWrite(sck, LOW);
      pinMode(mosi, OUTPUT); digitalWrite(mosi, LOW);
      delay(150);                                   // пауза без тактов - сброс интерфейса АЦП по таймауту
      bbXfer(sck, mosi, 0x06, halfs[h]);            // RESET
      delay(5);
      uint8_t r[4];
      for (uint8_t i = 0; i < 4; i++) { bbXfer(sck, mosi, 0x20 | (i << 2), halfs[h]); r[i] = bbXfer(sck, mosi, 0xFF, halfs[h]); }
      bbXfer(sck, mosi, 0x44, halfs[h]); bbXfer(sck, mosi, 0x60, halfs[h]);   // WREG r1 = 0x60
      bbXfer(sck, mosi, 0x24, halfs[h]); uint8_t w = bbXfer(sck, mosi, 0xFF, halfs[h]);
      bool ok = r[0] == 0 && r[1] == 0 && r[2] == 0 && r[3] == 0 && w == 0x60;
      found |= ok;
      Serial.print(F("SCAN SCK=D")); Serial.print(sck); Serial.print(F(" MOSI=D")); Serial.print(mosi);
      Serial.print(F(" clk=")); Serial.print(500000UL / halfs[h] / 1000); Serial.print(F("kHz after RESET:"));
      for (uint8_t i = 0; i < 4; i++) { Serial.print(' '); Serial.print(r[i], HEX); }
      Serial.print(F(" (need 0 0 0 0) write 60 read ")); Serial.print(w, HEX);
      Serial.println(ok ? F("  <-- OK") : F(""));
    }
  }
  pinMode(13, OUTPUT); pinMode(11, OUTPUT); digitalWrite(13, LOW);
  SPI.begin();
  delay(150);
  adsInit();
  Serial.print(F("SCAN done, hardware SPI adc=")); Serial.println(ads_ok ? 1 : 0);
  if (!found) Serial.println(F("SCAN: no variant answered - check SCK and MOSI wires (continuity D13/D11 -> ADC SCLK/DIN)"));
}

void adsStart(uint8_t ch)
{
  adsWreg(0, ch ? 0x5E : 0x0E);  // AIN2-AIN3 : AIN0-AIN1, усиление 128
  adsCmd(0x08);                  // START
  ads_busy = true;
  ads_t0 = millis();
}

// ---------------- цикл сверления ----------------
enum { ST_IDLE = 0, ST_MOVE = 1, ST_HOME_SEEK = 2, ST_HOME_OFF = 3, ST_SPINUP = 4, ST_FEED = 5, ST_DWELL = 6, ST_RETRACT = 7 };
uint8_t state = ST_IDLE;
long  dr_start = 0, dr_end = 0, dr_max = 0;
float dr_feed = 1;
float f_peak = 0;
uint8_t trip = 0;              // 1 - предел усилия, 2 - провал
const char* dr_reason = "";
unsigned long t_state = 0;

void onSample(uint8_t ch, long r)
{
  raw[ch] = r;
  if (taring) {
    if (tare_cnt[ch] < 32) { tare_sum[ch] += r; tare_cnt[ch]++; }
    if (tare_cnt[0] >= 32 && tare_cnt[1] >= 32) {
      off[0] = tare_sum[0] / 32; off[1] = tare_sum[1] / 32;
      taring = false; fflt = 0;
      Serial.print(F("EV TARED ")); Serial.print(off[0]); Serial.print(' '); Serial.println(off[1]);
    }
  }
  fch[ch] = (r - off[ch]) * k_ch[ch];
  if (ch == 1) {
    ftot = fch[0] + fch[1];
    fflt += 0.3f * (ftot - fflt);
    if (state == ST_FEED && !taring) {
      if (fflt > f_peak) f_peak = fflt;
      if (f_limit > 0 && fflt > f_limit) trip = 1;
      else if (bt_drop > 0 && f_peak >= bt_min && fflt < f_peak * (1.0f - bt_drop)) trip = 2;
    }
  }
}

void adsPoll()
{
  if (ads_hold) return;
  if (!ads_ok) {
    if (millis() - ads_retry_t > 1000) { ads_retry_t = millis(); adsInit(); }
    return;
  }
  if (!ads_busy) { adsStart(ads_ch); return; }
  if (digitalRead(PIN_DRDY) == LOW) {
    long r = adsRead();
    onSample(ads_ch, r);
    ads_ch ^= 1;
    adsStart(ads_ch);
  } else if (millis() - ads_t0 > 300) {
    ads_ok = false;
    Serial.println(F("EV ADC_TIMEOUT"));
  }
}

void startRetract(const char* reason)
{
  dr_reason = reason;
  hardStop();                         // подача - сразу стоп (скорость подачи мала)
  moveTo(dr_start, vmax);             // шпиндель крутится, пока сверло выходит
  state = ST_RETRACT;
  t_state = millis();
}

void drillTick()
{
  switch (state) {
    case ST_SPINUP:
      if ((int)pwm_cur == pwm_target && millis() - t_state > 100) {
        trip = 0; f_peak = 0; dr_max = dr_start;
        moveTo(dr_end, dr_feed);
        state = ST_FEED; t_state = millis();
      }
      break;
    case ST_FEED: {
      long p = getPos();
      if (p > dr_max) dr_max = p;
      if (trip == 1) { Serial.print(F("EV FORCE_LIMIT ")); Serial.println(fflt, 2); startRetract("FORCE"); }
      else if (trip == 2) { Serial.print(F("EV BREAKTHROUGH ")); Serial.print((p - dr_start) / spm, 3); Serial.print(' '); Serial.println(f_peak, 2); startRetract("BREAKTHROUGH"); }
      else if (motionDone()) { state = ST_DWELL; t_state = millis(); }
      break;
    }
    case ST_DWELL:
      if (millis() - t_state >= dwell_ms) startRetract("DONE");
      break;
    case ST_RETRACT:
      if (motionDone()) {
        pwm_target = 0;
        state = ST_IDLE;
        Serial.print(F("EV DRILL_END ")); Serial.print(dr_reason); Serial.print(' ');
        Serial.print((dr_max - dr_start) / spm, 3); Serial.print(' '); Serial.println(f_peak, 2);
      }
      break;
    default: break;
  }
}

// ---------------- хоминг ----------------
void homeStart()
{
  hardStop();
  homed = false;
  noInterrupts(); end_hit = false; end_guard = true; interrupts();
  if (endActive()) {                 // уже на концевике - сразу отъезд
    setPos(0);
    moveTo(mm2st(backoff), home_v);
    state = ST_HOME_OFF;
  } else {
    moveTo(getPos() - mm2st(travel * 1.5f + 10.0f), home_v);
    state = ST_HOME_SEEK;
  }
  t_state = millis();
}

void homeTick()
{
  if (state == ST_HOME_SEEK) {
    if (end_hit) {
      hardStop();
      noInterrupts(); end_hit = false; interrupts();
      setPos(0);
      moveTo(mm2st(backoff), home_v);
      state = ST_HOME_OFF;
    } else if (motionDone()) {
      state = ST_IDLE;
      Serial.println(F("EV ERR HOME_NOT_FOUND"));
    }
  } else if (state == ST_HOME_OFF && motionDone()) {
    state = ST_IDLE;
    if (endActive()) { Serial.println(F("EV ERR END_STUCK")); return; }
    setPos(0);
    homed = true;
    Serial.println(F("EV HOMED"));
  }
}

// ---------------- команды ----------------
char rx[72];
uint8_t rxn = 0;
unsigned long last_rx = 0;
bool wd_tripped = false;

bool busyDrill() { return state >= ST_SPINUP; }
bool busyHome()  { return state == ST_HOME_SEEK || state == ST_HOME_OFF; }

void stopAll(const char* why)
{
  hardStop();
  spindleOffNow();
  if (busyHome()) homed = false;
  state = ST_IDLE;
  Serial.print(F("EV STOPPED ")); Serial.println(why);
}

void printCfg()
{
  Serial.print(F("CFG SPM ")); Serial.print(spm, 3);
  Serial.print(F(" VMAX ")); Serial.print(vmax, 3);
  Serial.print(F(" ACC ")); Serial.print(acc, 3);
  Serial.print(F(" TRAVEL ")); Serial.print(travel, 3);
  Serial.print(F(" HOMEV ")); Serial.print(home_v, 3);
  Serial.print(F(" BACKOFF ")); Serial.print(backoff, 3);
  Serial.print(F(" ENDINV ")); Serial.print(end_inv ? 1 : 0);
  Serial.print(F(" DIRINV ")); Serial.print(dir_inv ? 1 : 0);
  Serial.print(F(" K0 ")); Serial.print(k_ch[0], 8);
  Serial.print(F(" K1 ")); Serial.print(k_ch[1], 8);
  Serial.print(F(" FMAX ")); Serial.print(f_limit, 3);
  Serial.print(F(" BTDROP ")); Serial.print(bt_drop, 3);
  Serial.print(F(" BTMIN ")); Serial.print(bt_min, 3);
  Serial.print(F(" DWELL ")); Serial.print(dwell_ms);
  Serial.print(F(" SPINMS ")); Serial.print(spin_ms);
  Serial.print(F(" WD ")); Serial.print(wd_ms);
  Serial.print(F(" DR ")); Serial.print(ads_dr);
  Serial.print(F(" TELEM ")); Serial.print(telem_ms);
  Serial.print(F(" OFF0 ")); Serial.print(off[0]);
  Serial.print(F(" OFF1 ")); Serial.println(off[1]);
}

void printHelp()
{
  Serial.println(F("HELP: PING | STOP | ABORT | HOME | ZERO | MOTOR 0|1 | MOVE mm [v] | JOG v | SPIN pwm(-255..255) |"));
  Serial.println(F("HELP: DRILL depth_mm feed_mm_s pwm | TARE | OFFS off0 off1 | SET key val | GET | ADC | ADCSCAN | LINE 13|11 0|1 | LINE OFF"));
  Serial.println(F("HELP: SET keys: SPM VMAX ACC TRAVEL HOMEV BACKOFF ENDINV DIRINV K0 K1 FMAX BTDROP BTMIN DWELL SPINMS WD DR TELEM"));
  Serial.println(F("HELP: T pos_um state flags(1 homed,2 end,4 adc,8 moving,16 motor on) pwm f0 f1 f raw0 raw1"));
}

bool setKey(const char* k, float x)
{
  if      (!strcasecmp(k, "SPM"))     { if (x <= 0) return false; spm = x; }
  else if (!strcasecmp(k, "VMAX"))    { if (x <= 0) return false; vmax = x; }
  else if (!strcasecmp(k, "ACC"))     { if (x <= 0) return false; acc = x; }
  else if (!strcasecmp(k, "TRAVEL"))  { if (x <= 0) return false; travel = x; }
  else if (!strcasecmp(k, "HOMEV"))   { if (x <= 0) return false; home_v = x; }
  else if (!strcasecmp(k, "BACKOFF")) { if (x < 0) return false; backoff = x; }
  else if (!strcasecmp(k, "ENDINV"))  { end_inv = x != 0; end_inv_v = end_inv; }
  else if (!strcasecmp(k, "DIRINV"))  { dir_inv = x != 0; }
  else if (!strcasecmp(k, "K0"))      { k_ch[0] = x; }
  else if (!strcasecmp(k, "K1"))      { k_ch[1] = x; }
  else if (!strcasecmp(k, "FMAX"))    { f_limit = x; }
  else if (!strcasecmp(k, "BTDROP"))  { if (x < 0 || x >= 1) return false; bt_drop = x; }
  else if (!strcasecmp(k, "BTMIN"))   { bt_min = x; }
  else if (!strcasecmp(k, "DWELL"))   { dwell_ms = (unsigned int)x; }
  else if (!strcasecmp(k, "SPINMS"))  { spin_ms = (unsigned int)x; }
  else if (!strcasecmp(k, "WD"))      { wd_ms = (unsigned int)x; }
  else if (!strcasecmp(k, "DR"))      { if (x < 0 || x > 6) return false; ads_dr = (uint8_t)x; adsInit(); }
  else if (!strcasecmp(k, "TELEM"))   { if (x < 5) return false; telem_ms = (unsigned int)x; }
  else return false;
  return true;
}

void reply(bool ok, const char* cmd, const __FlashStringHelper* why = 0)
{
  Serial.print(ok ? F("OK ") : F("ERR "));
  Serial.print(cmd);
  if (why) { Serial.print(' '); Serial.print(why); }
  Serial.println();
}

void handle(char* line)
{
  char* cmd = strtok(line, " \t");
  if (!cmd) return;
  for (char* c = cmd; *c; c++) *c = toupper(*c);
  char* a1 = strtok(0, " \t");
  char* a2 = strtok(0, " \t");
  char* a3 = strtok(0, " \t");

  if (!strcmp(cmd, "PING")) return;                       // только продлевает сторожевой таймер
  if (!strcmp(cmd, "STOP")) { stopAll("CMD"); reply(true, cmd); return; }
  if (!strcmp(cmd, "GET"))  { printCfg(); return; }
  if (!strcmp(cmd, "HELP")) { printHelp(); return; }
  if (!strcmp(cmd, "ADC"))  { adsDiag(); return; }
  if (!strcmp(cmd, "LINE")) {
    // LINE 13 1 / LINE 11 0 - держать уровень на линии SPI для замера мультиметром на плате АЦП; LINE OFF - вернуть SPI
    if (a1 && !strcasecmp(a1, "OFF")) { ads_hold = false; SPI.begin(); adsInit(); Serial.print(F("LINE off, adc=")); Serial.println(ads_ok ? 1 : 0); return; }
    int pin = a1 ? atoi(a1) : -1, lv = a2 ? atoi(a2) : -1;
    if ((pin != 11 && pin != 13) || (lv != 0 && lv != 1)) { reply(false, cmd, F("USE: LINE 13|11 0|1 or LINE OFF")); return; }
    SPI.end();
    ads_ok = false; ads_hold = true;   // не трогать SPI, пока идёт замер
    pinMode(pin, OUTPUT); digitalWrite(pin, lv);
    Serial.print(F("LINE D")); Serial.print(pin); Serial.print(F(" = ")); Serial.print(lv);
    Serial.println(pin == 13 ? F(" -> measure SCLK-DGND on ADC board") : F(" -> measure DIN-DGND on ADC board"));
    return;
  }
  if (!strcmp(cmd, "ADCSCAN")) { if (busyDrill() || busyHome()) { reply(false, cmd, F("BUSY")); return; } adsScan(); return; }
  if (!strcmp(cmd, "ABORT")) {
    if (state == ST_SPINUP || state == ST_FEED || state == ST_DWELL) startRetract("ABORT");
    else if (!busyDrill()) { softStop(); pwm_target = 0; if (busyHome()) { state = ST_IDLE; homed = false; } }
    reply(true, cmd); return;
  }
  if (!strcmp(cmd, "SET")) {
    if (!a1 || !a2) { reply(false, cmd, F("ARGS")); return; }
    if (busyDrill() || busyHome()) { reply(false, cmd, F("BUSY")); return; }
    reply(setKey(a1, atof(a2)), cmd, 0); return;
  }
  if (busyDrill() || busyHome()) { reply(false, cmd, F("BUSY")); return; }

  if (!strcmp(cmd, "MOTOR")) {
    if (!a1) { reply(false, cmd, F("ARGS")); return; }
    if (atoi(a1)) motorEnable(true);
    else { hardStop(); motorEnable(false); homed = false; state = ST_IDLE; }   // без момента вал можно провернуть - ноль теряется
    reply(true, cmd); return;
  }
  if (!strcmp(cmd, "HOME")) { motorEnable(true); homeStart(); reply(true, cmd); return; }
  if (!strcmp(cmd, "ZERO")) { motorEnable(true); hardStop(); setPos(0); homed = true; state = ST_IDLE; reply(true, cmd); return; }
  if (!strcmp(cmd, "TARE")) {
    tare_sum[0] = tare_sum[1] = 0; tare_cnt[0] = tare_cnt[1] = 0; taring = true;
    reply(ads_ok, cmd, ads_ok ? 0 : F("NO_ADC")); return;
  }
  if (!strcmp(cmd, "OFFS")) {
    if (!a1 || !a2) { reply(false, cmd, F("ARGS")); return; }
    off[0] = atol(a1); off[1] = atol(a2); reply(true, cmd); return;
  }
  if (!strcmp(cmd, "SPIN")) {
    if (!a1) { reply(false, cmd, F("ARGS")); return; }
    pwm_target = constrain(atoi(a1), -255, 255); reply(true, cmd); return;
  }
  if (!strcmp(cmd, "JOG")) {
    if (!a1) { reply(false, cmd, F("ARGS")); return; }
    float jv = atof(a1);
    if (jv > vmax) jv = vmax;
    if (jv < -vmax) jv = -vmax;
    if (jv == 0) { softStop(); state = ST_IDLE; reply(true, cmd); return; }
    motorEnable(true);
    long p = getPos();
    long t = homed ? (jv > 0 ? mm2st(travel) : 0) : (jv > 0 ? p + 1000000L : p - 1000000L);
    moveTo(t, fabs(jv));
    state = ST_MOVE; reply(true, cmd); return;
  }
  if (!strcmp(cmd, "MOVE")) {
    if (!a1) { reply(false, cmd, F("ARGS")); return; }
    if (!homed) { reply(false, cmd, F("NOT_HOMED")); return; }
    if (!motor_on) { reply(false, cmd, F("MOTOR_OFF")); return; }
    float mm = atof(a1);
    if (mm < 0 || mm > travel) { reply(false, cmd, F("RANGE")); return; }
    float mv = a2 ? atof(a2) : vmax;
    if (mv <= 0 || mv > vmax) mv = vmax;
    moveTo(mm2st(mm), mv);
    state = ST_MOVE; reply(true, cmd); return;
  }
  if (!strcmp(cmd, "DRILL")) {
    if (!a1 || !a2 || !a3) { reply(false, cmd, F("ARGS")); return; }
    if (!homed) { reply(false, cmd, F("NOT_HOMED")); return; }
    if (!motor_on) { reply(false, cmd, F("MOTOR_OFF")); return; }
    float depth = atof(a1), feed = atof(a2);
    int pwm = constrain(atoi(a3), -255, 255);
    if (depth <= 0 || feed <= 0 || pwm == 0) { reply(false, cmd, F("ARGS")); return; }
    if ((f_limit > 0 || bt_drop > 0) && !ads_ok) { reply(false, cmd, F("NO_ADC")); return; }
    long p = getPos();
    long e = p + mm2st(depth);
    if (e > mm2st(travel)) { reply(false, cmd, F("RANGE")); return; }
    hardStop();
    dr_start = p; dr_end = e; dr_max = p;
    dr_feed = feed > vmax ? vmax : feed;
    pwm_target = pwm;
    trip = 0; f_peak = 0;
    state = ST_SPINUP; t_state = millis();
    reply(true, cmd); return;
  }
  reply(false, cmd, F("UNKNOWN"));
}

void serialPoll()
{
  while (Serial.available()) {
    char c = Serial.read();
    if (c == '\r') continue;
    if (c == '\n') {
      rx[rxn] = 0;
      last_rx = millis(); wd_tripped = false;
      if (rxn) handle(rx);
      rxn = 0;
    } else if (rxn < sizeof(rx) - 1) rx[rxn++] = c;
  }
}

void watchdogTick()
{
  if (wd_ms == 0 || wd_tripped) return;
  bool active = state != ST_IDLE || pwm_target != 0 || !motionDone();
  if (!active || millis() - last_rx <= wd_ms) return;
  wd_tripped = true;
  Serial.println(F("EV WDOG"));
  if (state == ST_SPINUP || state == ST_FEED || state == ST_DWELL) startRetract("WDOG");
  else if (state != ST_RETRACT) stopAll("WDOG");
}

void telemetry()
{
  long p = getPos();
  uint8_t fl = (homed ? 1 : 0) | (endActive() ? 2 : 0) | (ads_ok ? 4 : 0) | (motionDone() ? 0 : 8) | (motor_on ? 16 : 0);
  Serial.print(F("T "));
  Serial.print(lround(p * 1000.0f / spm)); Serial.print(' ');
  Serial.print(state); Serial.print(' ');
  Serial.print(fl); Serial.print(' ');
  Serial.print(pwm_out); Serial.print(' ');
  Serial.print(fch[0], 3); Serial.print(' ');
  Serial.print(fch[1], 3); Serial.print(' ');
  Serial.print(fflt, 3); Serial.print(' ');
  Serial.print(raw[0]); Serial.print(' ');
  Serial.println(raw[1]);
}

// ---------------- setup / loop ----------------
void setup()
{
  pinMode(PIN_STEP, OUTPUT); digitalWrite(PIN_STEP, LOW);
  pinMode(PIN_DIR, OUTPUT);  digitalWrite(PIN_DIR, LOW);
  pinMode(PIN_EN, OUTPUT);
  motorEnable(true);                 // мотор подачи держит сразу после включения
  pinMode(PIN_END, INPUT_PULLUP);    // обрыв провода = "сработал": хоминг остановится с ошибкой
  pinMode(PIN_RPWM, OUTPUT); pinMode(PIN_LPWM, OUTPUT);
  analogWrite(PIN_RPWM, 0);  analogWrite(PIN_LPWM, 0);
  pinMode(PIN_DRDY, INPUT_PULLUP);
  pinMode(PIN_SS, OUTPUT);

  Serial.begin(250000);
  SPI.begin();
  adsInit();

  noInterrupts();
  TCCR1A = 0;
  TCCR1B = _BV(WGM12) | _BV(CS10);       // CTC, без делителя
  OCR1A  = F_CPU / ISR_HZ - 1;
  TIMSK1 = _BV(OCIE1A);
  interrupts();

  last_rx = millis();
  Serial.print(F("READY drill_unit_1512 adc=")); Serial.println(ads_ok ? 1 : 0);
  if (!ads_ok) adsDiag();
}

void loop()
{
  static unsigned long t_ctrl = micros(), t_tel = 0;
  serialPoll();
  adsPoll();

  unsigned long now = micros();
  if (now - t_ctrl >= 1000) {
    float dt = (now - t_ctrl) * 1e-6f;
    if (dt > 0.01f) dt = 0.01f;
    t_ctrl = now;

    // концевик при движении назад вне хоминга - потеряны шаги или препятствие
    if (end_hit && !busyHome()) {
      noInterrupts(); end_hit = false; interrupts();
      bool was_drill = busyDrill(), was_homed = homed;
      hardStop();
      homed = false;
      if (was_drill) { spindleOffNow(); state = ST_IDLE; }
      else if (state == ST_MOVE) state = ST_IDLE;
      // до хоминга концевик при JOG назад - штатная остановка; после хоминга - потеря шагов
      Serial.println(was_homed ? F("EV ERR END_HIT") : F("EV END_HIT"));
    }

    motionTick(dt);
    spindleTick(dt);
    homeTick();
    drillTick();
    if (state == ST_MOVE && motionDone()) state = ST_IDLE;
    watchdogTick();
  }

  if (millis() - t_tel >= telem_ms) { t_tel = millis(); telemetry(); }
}

/* Команды (строка, '\n'):
   PING                      - продлить сторожевой таймер (ПК шлёт каждые 100 мс)
   STOP                      - аварийно: подача стоп сразу, шпиндель выкл
   ABORT                     - прервать сверление: подача стоп, отвод в точку начала, затем шпиндель выкл
   HOME                      - поиск концевика, отъезд BACKOFF, ноль
   ZERO                      - принять текущее положение за ноль (без концевика, для проверки)
   MOTOR 0|1                 - отпустить вал подачи (EN=HIGH, ноль сбрасывается) / включить драйвер; HOME и JOG включают сами
   MOVE mm [v]               - в абсолютное положение 0..TRAVEL, скорость v (по умолчанию VMAX)
   JOG v                     - движение со скоростью v (мм/с, знак - направление), JOG 0 - стоп
   SPIN pwm                  - шпиндель -255..255
   DRILL depth feed pwm      - цикл: разгон шпинделя, подача на depth мм от текущего положения со скоростью feed,
                               выдержка DWELL, отвод в точку начала, шпиндель выкл.
                               Прерывается пределом усилия FMAX, провалом (BTDROP/BTMIN), ABORT, сторожевым таймером.
   TARE                      - ноль усилия (среднее 32 выборок каждого канала)
   OFFS off0 off1            - задать нули каналов (сохранённые на ПК)
   SET key val / GET         - настройки
   ADC                       - диагностика АЦП: прочитанные регистры, линии DRDY и DOUT
   LINE 13|11 0|1, LINE OFF  - держать уровень на SCK (D13) или MOSI (D11) для замера на плате АЦП; OFF - вернуть SPI
   ADCSCAN                   - перебор: SCK/MOSI как в схеме и переставленные, быстрый и медленный такт (программный SPI)
   Ответы: OK cmd | ERR cmd причина
   События: EV HOMED | EV TARED off0 off1 | EV FORCE_LIMIT f | EV BREAKTHROUGH depth fpeak |
            EV DRILL_END причина глубина fpeak | EV STOPPED причина | EV WDOG | EV ADC_TIMEOUT | EV ERR ...
   Телеметрия: T pos_um state flags pwm f0 f1 f raw0 raw1
     state: 0 ожидание, 1 перемещение, 2 поиск концевика, 3 отъезд, 4 разгон шпинделя, 5 подача, 6 выдержка, 7 отвод
*/
