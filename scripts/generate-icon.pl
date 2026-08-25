#!/usr/bin/perl
# Draws the P1Z.SPLITSFX application icon.
#
#   perl scripts/generate-icon.pl --variant=split out.ico     multi-resolution .ico
#   perl scripts/generate-icon.pl --variant=cut --png=256 x.png   one PNG, for review
#
# Shapes are signed-distance fields, so every size is drawn from the geometry
# rather than resampled from one bitmap. Small entries also drop to fewer, fatter
# shapes: scaling the 256px art down is what turns a 16px taskbar icon to mush.
use strict;
use warnings;

my $variant = 'split';
my $png_size = 0;
my @args;
for (@ARGV) {
    if (/^--variant=(\w+)$/)  { $variant = $1 }
    elsif (/^--png=(\d+)$/)   { $png_size = $1 }
    else                      { push @args, $_ }
}
my $OUT = $args[0] // 'src/SplitSfx.App/Assets/P1Z.SPLITSFX.ico';
my @SIZES = $png_size ? ($png_size) : (16, 24, 32, 48, 64, 128, 256);
my $SS = 4;

my $TILE_INSET  = 0.015;
my $TILE_RADIUS = 0.235;
my $BORDER      = 0.028;

my @TILE_TOP    = (25, 29, 37);
my @TILE_BOTTOM = (10, 12, 16);
my @BORDER_RGB  = (58, 66, 80);
my @GLOW        = (169, 190, 255);
my @WAVE_TOP    = (255, 255, 255);
my @WAVE_BOTTOM = (169, 178, 194);
my @SEAM        = (245, 248, 255);

sub sd_round_rect {
    my ($px, $py, $cx, $cy, $hx, $hy, $r) = @_;
    my $qx = abs($px - $cx) - ($hx - $r);
    my $qy = abs($py - $cy) - ($hy - $r);
    my $ox = $qx > 0 ? $qx : 0;
    my $oy = $qy > 0 ? $qy : 0;
    my $inner = $qx > $qy ? $qx : $qy;
    $inner = 0 if $inner > 0;
    return sqrt($ox * $ox + $oy * $oy) + $inner - $r;
}
sub lerp { my ($a,$b,$t)=@_; $t=0 if $t<0; $t=1 if $t>1; return $a+($b-$a)*$t }
sub over {
    my ($dst, $r, $g, $b, $a) = @_;
    return if $a <= 0;
    $a = 1 if $a > 1;
    my $inv = 1 - $a;
    $dst->[0] = $r*$a + $dst->[0]*$inv;
    $dst->[1] = $g*$a + $dst->[1]*$inv;
    $dst->[2] = $b*$a + $dst->[2]*$inv;
    $dst->[3] = $a + $dst->[3]*$inv;
}

# --- variant geometry -----------------------------------------------------
# Each entry: seam half-width, seam half-height, bar half-width, bars, extra
my %SPLIT = (
    tiny => [0.052, 0.330, 0.098, [[0.245,0.190],[0.755,0.190]]],
    mid  => [0.034, 0.340, 0.064, [[0.180,0.150],[0.352,0.290],[0.648,0.290],[0.820,0.150]]],
    full => [0.020, 0.345, 0.039, [[0.139,0.115],[0.259,0.200],[0.379,0.295],
                                   [0.621,0.295],[0.741,0.200],[0.861,0.115]]],
);
# The bracket variant states the actual gesture: a selection drawn around sound.
my %BRACKET = (
    tiny => [0.000, 0.000, 0.072, [[0.500,0.230]]],
    mid  => [0.000, 0.000, 0.050, [[0.372,0.150],[0.500,0.265],[0.628,0.185]]],
    full => [0.000, 0.000, 0.032, [[0.320,0.115],[0.410,0.215],[0.500,0.310],
                                   [0.590,0.185],[0.680,0.130]]],
);
my ($SEAM_HW,$SEAM_HH,$BAR_HW,$BARS);
sub use_geometry {
    my ($size) = @_;
    my $key = $size <= 20 ? 'tiny' : $size <= 48 ? 'mid' : 'full';
    my $table = $variant eq 'bracket' ? \%BRACKET : \%SPLIT;
    ($SEAM_HW,$SEAM_HH,$BAR_HW,$BARS) = @{$table->{$key}};
}

sub sample {
    my ($x, $y) = @_;
    my $px = [0,0,0,0];
    my $tile_h = 0.5 - $TILE_INSET;
    my $tile = sd_round_rect($x, $y, 0.5, 0.5, $tile_h, $tile_h, $TILE_RADIUS);
    return $px if $tile > 0;

    # The cut variant inverts the whole thing: a solid light chip sliced in two.
    # It has the boldest silhouette, which is what survives at 16px.
    if ($variant eq 'cut') {
        my $t = ($y - $TILE_INSET) / (1 - 2*$TILE_INSET);
        over($px, lerp(255,196,$t), lerp(255,204,$t), lerp(255,218,$t), 1);
        my $gap = 0.052;
        if (abs($x - 0.5) < $gap) {
            over($px, @TILE_BOTTOM, 1);
            my $d = abs($x - 0.5) / $gap;
            over($px, @GLOW, 0.22 * (1 - $d));
        }
        # A wave cut into each half, so the chip still reads as audio.
        for my $bar ([0.20,0.115],[0.315,0.200],[0.685,0.200],[0.80,0.115]) {
            my ($cx,$hh) = @$bar;
            next if abs($x - $cx) > 0.040;
            over($px, @TILE_TOP, 0.90)
                if sd_round_rect($x,$y,$cx,0.5,0.040,$hh,0.040) <= 0;
        }
        return $px;
    }

    my $t = ($y - $TILE_INSET) / (1 - 2*$TILE_INSET);
    over($px, lerp($TILE_TOP[0],$TILE_BOTTOM[0],$t),
              lerp($TILE_TOP[1],$TILE_BOTTOM[1],$t),
              lerp($TILE_TOP[2],$TILE_BOTTOM[2],$t), 1);
    my $dx = $x - 0.5; my $dy = $y - 0.28;
    my $dist = sqrt($dx*$dx + $dy*$dy);
    over($px, @GLOW, 0.085 * (1 - $dist/0.62)) if $dist < 0.62;
    over($px, @BORDER_RGB, 1) if $tile > -$BORDER;

    if ($variant eq 'bracket') {
        # Two square brackets, drawn as a stem plus two arms per side.
        my $bx = 0.185; my $bh = 0.300; my $stem = 0.030; my $arm = 0.082;
        for my $side (-1, 1) {
            my $cx = 0.5 + $side * (0.5 - $bx);
            over($px, @SEAM, 1)
                if sd_round_rect($x,$y,$cx,0.5,$stem/2,$bh,$stem/2) <= 0;
            for my $end (-1, 1) {
                my $ay = 0.5 + $end * ($bh - $stem/2);
                over($px, @SEAM, 1)
                    if sd_round_rect($x,$y,$cx + $side*(-$arm/2 + $stem/2), $ay,
                                     $arm/2, $stem/2, $stem/2) <= 0;
            }
        }
    } else {
        my $halo = $SEAM_HW * 3.2;
        my $seam_dx = abs($x - 0.5);
        if ($seam_dx < $halo && abs($y - 0.5) < $SEAM_HH + $SEAM_HW) {
            over($px, @GLOW, 0.34 * (1 - $seam_dx/$halo));
        }
    }

    my $wave_t = ($y - 0.205) / 0.59;
    my @wave = (lerp($WAVE_TOP[0],$WAVE_BOTTOM[0],$wave_t),
                lerp($WAVE_TOP[1],$WAVE_BOTTOM[1],$wave_t),
                lerp($WAVE_TOP[2],$WAVE_BOTTOM[2],$wave_t));
    for my $bar (@$BARS) {
        my ($cx,$hh) = @$bar;
        next if abs($x - $cx) > $BAR_HW;
        over($px, @wave, 1) if sd_round_rect($x,$y,$cx,0.5,$BAR_HW,$hh,$BAR_HW) <= 0;
    }
    over($px, @SEAM, 1)
        if $SEAM_HW > 0 && sd_round_rect($x,$y,0.5,0.5,$SEAM_HW,$SEAM_HH,$SEAM_HW) <= 0;
    return $px;
}

# Bottom-up 32bpp BGRA, the layout a BMP-backed ICO entry wants.
sub render {
    my ($size) = @_;
    my $rows = '';
    my $step = 1 / ($size * $SS);
    my $count = $SS * $SS;
    for (my $row = $size - 1; $row >= 0; $row--) {
        for my $col (0 .. $size - 1) {
            my ($r,$g,$b,$a) = (0,0,0,0);
            for my $sy (0 .. $SS-1) {
                my $y = ($row*$SS + $sy + 0.5) * $step;
                for my $sx (0 .. $SS-1) {
                    my $p = sample(($col*$SS + $sx + 0.5) * $step, $y);
                    $r += $p->[0]*$p->[3]; $g += $p->[1]*$p->[3];
                    $b += $p->[2]*$p->[3]; $a += $p->[3];
                }
            }
            $a /= $count;
            if ($a <= 0) { $rows .= pack('C4',0,0,0,0); next }
            my $s = 1/($count*$a);
            my @c = map { my $v = int($_*$s + 0.5); $v > 255 ? 255 : $v } ($b,$g,$r);
            $rows .= pack('C4', @c, int($a*255 + 0.5));
        }
    }
    return $rows;
}

sub crc32 {
    my $c = 0xFFFFFFFF;
    for my $b (unpack('C*', shift)) {
        $c ^= $b;
        $c = ($c & 1) ? (0xEDB88320 ^ ($c >> 1)) : ($c >> 1) for 1..8;
    }
    return $c ^ 0xFFFFFFFF;
}
sub png_chunk { my ($t,$p)=@_; return pack('N',length($p)).$t.$p.pack('N',crc32($t.$p)) }

if ($png_size) {
    use_geometry($png_size);
    my $bgra = render($png_size);
    my ($w,$h) = ($png_size,$png_size);
    my $raw = '';
    for (my $row = $h-1; $row >= 0; $row--) {          # BGRA bottom-up -> RGBA top-down
        $raw .= "\x00";
        my $line = substr($bgra, $row*$w*4, $w*4);
        for my $c (0..$w-1) {
            my ($b,$g,$r,$a) = unpack('C4', substr($line, $c*4, 4));
            $raw .= pack('C4',$r,$g,$b,$a);
        }
    }
    my ($aa,$bb) = (1,0);
    for my $byte (unpack('C*',$raw)) { $aa=($aa+$byte)%65521; $bb=($bb+$aa)%65521 }
    my $z = "\x78\x01";                                 # stored deflate; no zlib here
    for (my $p=0; $p<length($raw); $p+=65535) {
        my $blk = substr($raw,$p,65535);
        $z .= pack('C',($p+65535 >= length($raw)) ? 1 : 0)
            . pack('v',length($blk)) . pack('v', ~length($blk) & 0xFFFF) . $blk;
    }
    $z .= pack('N', ($bb<<16)|$aa);
    open(my $o,'>',$OUT) or die "cannot write $OUT: $!"; binmode $o;
    print $o "\x89PNG\r\n\x1a\n",
             png_chunk('IHDR', pack('NNCCCCC',$w,$h,8,6,0,0,0)),
             png_chunk('IDAT',$z), png_chunk('IEND','');
    close $o;
    printf STDERR "wrote %s (%s, %dpx)\n", $OUT, $variant, $png_size;
    exit 0;
}

my (@entries, @blobs);
for my $size (@SIZES) {
    use_geometry($size);
    my $xor = render($size);
    my $mask_stride = int(($size + 31)/32) * 4;
    my $and = "\x00" x ($mask_stride * $size);   # 32bpp alpha decides; mask stays clear
    push @blobs, pack('VVVvvVVVVVV', 40, $size, $size*2, 1, 32, 0,
                      length($xor)+length($and), 0, 0, 0, 0) . $xor . $and;
    push @entries, $size;
}
my $offset = 6 + 16*scalar(@entries);
my $dir = pack('vvv', 0, 1, scalar(@entries));
for my $i (0..$#entries) {
    my $size = $entries[$i];
    $dir .= pack('CCCCvvVV', $size >= 256 ? 0 : $size, $size >= 256 ? 0 : $size,
                 0, 0, 1, 32, length($blobs[$i]), $offset);
    $offset += length($blobs[$i]);
}
open(my $fh, '>', $OUT) or die "cannot write $OUT: $!"; binmode $fh;
print $fh $dir, join('', @blobs);
close $fh;
printf STDERR "wrote %s (%s, %d bytes, %d entries)\n", $OUT, $variant, -s $OUT, scalar(@entries);
